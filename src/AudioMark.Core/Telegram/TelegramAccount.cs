using System.Text.Json;

namespace AudioMark.Core.Telegram;

/// <summary>На каком шаге вход в аккаунт Telegram.</summary>
public enum SignInStep
{
    Loading, NeedKeys, NeedPhone, NeedCode, NeedEmail, NeedEmailCode, NeedPassword,
    /// <summary>Telegram требует то, что можно сделать только в его собственном приложении.</summary>
    NeedOfficialApp, Ready
}

/// <param name="Detail">Имя аккаунта, номер телефона, подсказка к паролю или причина отказа — смотря по шагу.</param>
public sealed record SignInState(SignInStep Step, string Detail = "");

/// <summary>Ключи приложения и ключ, которым TDLib шифрует сеанс на диске. Хранит их вызывающая сторона.</summary>
public sealed record TelegramKeys(int ApiId, string ApiHash, string DatabaseKey)
{
    public bool Ready => ApiId != 0 && ApiHash.Length > 0;
    /// <summary>Чтобы ключи не попали в журнал ошибок, если кто-то выведет запись целиком.</summary>
    public override string ToString() => Ready ? "Ключи введены" : "Ключей нет";
}

/// <summary>
/// Вход в аккаунт владельца по его api_id и api_hash. Перенесено из программы «МедиаСейф» и упрощено.
/// Сеанс хранит TDLib в зашифрованном виде; в ключ для слушателей из него не попадает ничего.
/// </summary>
public sealed class TelegramAccount
{
    private enum Stage { Closed, Opening, WaitsParameters, Working }

    private readonly TdClient _td;
    private readonly string _directory, _version;
    private readonly SemaphoreSlim _turn = new(1, 1); // запуск, смена ключей и выход идут строго по очереди
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile Stage _stage = Stage.Closed;
    private volatile bool _leaving;
    private TelegramKeys _keys;
    private volatile SignInState _state = new(SignInStep.Loading);

    public TelegramAccount(TdClient td, string directory, TelegramKeys keys, string version)
    {
        (_td, _directory, _keys, _version) = (td, directory, keys, version);
        td.On("updateAuthorizationState", u => { if (u.Obj("authorization_state") is { } s) OnState(s); });
    }

    public SignInState State
    {
        get => _state;
        private set { _state = value; Changed?.Invoke(value); }
    }

    /// <summary>Приходит из потока TDLib.</summary>
    public event Action<SignInState>? Changed;

    public Task StartAsync() => InTurn(async () =>
    {
        if (_keys.Ready) await Open().ConfigureAwait(false); else State = new(SignInStep.NeedKeys);
    });

    public Task UseKeysAsync(TelegramKeys keys) => InTurn(async () =>
    {
        _keys = keys;
        State = new(SignInStep.Loading);
        if (_stage == Stage.Closed) await Open().ConfigureAwait(false);
        else if (_stage == Stage.WaitsParameters) await Configure().ConfigureAwait(false);
        else if (_stage == Stage.Working) await _td.Call("destroy").ConfigureAwait(false); // ключи задаются один раз: откроется новый экземпляр
    });

    public Task SendPhoneAsync(string phone) => _td.Call("setAuthenticationPhoneNumber", ("phone_number", phone));
    public Task SendCodeAsync(string code) => _td.Call("checkAuthenticationCode", ("code", code));
    public Task ResendCodeAsync() => _td.Call("resendAuthenticationCode", ("reason", Td.Make("resendCodeReasonUserRequest")));
    public Task SendEmailAsync(string email) => _td.Call("setAuthenticationEmailAddress", ("email_address", email));
    public Task SendEmailCodeAsync(string code) => _td.Call("checkAuthenticationEmailCode", ("code", Td.Make("emailAddressAuthenticationCode", ("code", code))));
    public Task SendPasswordAsync(string password) => _td.Call("checkAuthenticationPassword", ("password", password));

    /// <summary>Завершает сеанс на серверах Telegram и стирает его с компьютера.</summary>
    public Task SignOutAsync() => InTurn(async () =>
    {
        State = new(SignInStep.Loading);
        await _td.Call("logOut").ConfigureAwait(false);
    });

    /// <summary>Закрывает TDLib перед закрытием окна, чтобы она дописала своё на диск.</summary>
    public async Task CloseAsync(TimeSpan patience)
    {
        _leaving = true;
        if (_stage == Stage.Closed) return;
        _ = _td.Call("close").ContinueWith(t => t.Exception, TaskScheduler.Default);
        await Task.WhenAny(_closed.Task, Task.Delay(patience)).ConfigureAwait(false);
    }

    private async Task InTurn(Func<Task> work)
    {
        await _turn.WaitAsync().ConfigureAwait(false);
        try { await work().ConfigureAwait(false); }
        finally { _turn.Release(); }
    }

    private Task Open()
    {
        if (_stage != Stage.Closed || _leaving) return Task.CompletedTask;
        _stage = Stage.Opening;
        return Task.Run(_td.Open); // здесь впервые загружается большая библиотека, окно ждать её не должно
    }

    private void OnState(JsonElement s)
    {
        switch (s.Type())
        {
            case "authorizationStateWaitTdlibParameters":
                _stage = Stage.WaitsParameters;
                Watch(InTurn(Configure));
                break;
            case "authorizationStateWaitPhoneNumber": State = new(SignInStep.NeedPhone); break;
            case "authorizationStateWaitCode":
                bool app = s.Obj("code_info")?.Obj("type")?.Type() == "authenticationCodeTypeTelegramMessage";
                State = new(SignInStep.NeedCode, (app ? "Код пришёл в приложение Telegram" : "Код отправлен по СМС или звонком") + (s.Obj("code_info")?.Str("phone_number") is { Length: > 0 } p ? $", номер +{p.TrimStart('+')}." : "."));
                break;
            case "authorizationStateWaitEmailAddress": State = new(SignInStep.NeedEmail); break;
            case "authorizationStateWaitEmailCode": State = new(SignInStep.NeedEmailCode, s.Obj("code_info")?.Str("email_address_pattern") ?? ""); break;
            case "authorizationStateWaitPassword": State = new(SignInStep.NeedPassword, s.Str("password_hint")); break;
            case "authorizationStateWaitRegistration": State = new(SignInStep.NeedOfficialApp, "Этот номер в Telegram не зарегистрирован. Зарегистрируйтесь в приложении Telegram и вернитесь сюда."); break;
            case "authorizationStateWaitPremiumPurchase": State = new(SignInStep.NeedOfficialApp, "Telegram просит войти через своё приложение. Войдите там и попробуйте снова."); break;
            case "authorizationStateReady": Watch(OnReady()); break;
            case "authorizationStateLoggingOut" or "authorizationStateClosing": State = new(SignInStep.Loading); break;
            case "authorizationStateClosed":
                _stage = Stage.Closed;
                if (_leaving) _closed.TrySetResult(); else Watch(InTurn(Open));
                break;
        }
    }

    private void Watch(Task task) => task.ContinueWith(t => State = new(SignInStep.NeedKeys, t.Exception!.InnerException?.Message ?? ""), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private async Task Configure()
    {
        if (_stage != Stage.WaitsParameters) return;
        if (!_keys.Ready) { State = new(SignInStep.NeedKeys); return; }
        _stage = Stage.Working;
        try
        {
            try { await SendParameters().ConfigureAwait(false); }
            catch (TdError e) when (e.Message.Contains("encryption key", StringComparison.OrdinalIgnoreCase))
            {
                Directory.Delete(_directory, true); // ключ от сеанса утерян, открыть его уже нельзя — вход начинается заново
                await SendParameters().ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is TdError or IOException or UnauthorizedAccessException)
        {
            _stage = Stage.WaitsParameters;
            State = new(SignInStep.NeedKeys, TelegramText.Explain(e));
        }
    }

    private async Task SendParameters()
    {
        Directory.CreateDirectory(_directory);
        await _td.Call("setTdlibParameters", ("use_test_dc", false),
            ("database_directory", Path.Combine(_directory, "db")), ("files_directory", Path.Combine(_directory, "files")), ("database_encryption_key", _keys.DatabaseKey),
            ("use_file_database", false), ("use_chat_info_database", true), ("use_message_database", false), ("use_secret_chats", false),
            ("api_id", _keys.ApiId), ("api_hash", _keys.ApiHash), ("system_language_code", "ru"), ("device_model", "AudioMark"), ("system_version", "Windows"), ("application_version", _version)).ConfigureAwait(false);
    }

    private async Task OnReady()
    {
        string name = "";
        try { var me = await _td.Call("getMe").ConfigureAwait(false); name = $"{me.Str("first_name")} {me.Str("last_name")}".Trim(); }
        catch (TdError) { /* вход выполнен, просто имя сейчас не узнать */ }
        State = new(SignInStep.Ready, name);
    }
}

/// <summary>Отказы Telegram обычными словами.</summary>
public static class TelegramText
{
    public static string Explain(Exception error)
    {
        string text = error.Message, low = text.ToLowerInvariant();
        if (System.Text.RegularExpressions.Regex.Match(text, @"(?:retry after |_WAIT_)(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } wait)
            return $"Telegram просит подождать {Math.Max(1, int.Parse(wait.Groups[1].Value) / 60)} мин и повторить.";
        return low switch
        {
            _ when low.Contains("phone_number_invalid") => "Номер телефона написан неверно. Нужен вид +79001234567.",
            _ when low.Contains("phone_code_invalid") || low.Contains("invalid code") => "Код неверный. Проверьте и введите ещё раз.",
            _ when low.Contains("phone_code_expired") => "Код устарел. Запросите новый.",
            _ when low.Contains("password_hash_invalid") || low.Contains("invalid password") => "Облачный пароль неверный.",
            _ when low.Contains("api_id_invalid") || low.Contains("api_id_published") || low.Contains("valid api_id") => "Telegram не принял API ID или API Hash. Скопируйте их ещё раз с my.telegram.org.",
            _ when low.Contains("lock file") || low.Contains("already in use") => "Вход занят другой копией AudioMark. Закройте её и попробуйте снова.",
            _ when low.Contains("channels_too_much") => "У аккаунта слишком много групп и каналов: удалите ненужные в Telegram.",
            _ when low.Contains("username_not_occupied") || low.Contains("username_invalid") => "Telegram не нашёл такого бота.",
            _ when low.Contains("chat not found") || low.Contains("channel_private") || low.Contains("channel_invalid") => "Закрытой группы больше нет, или доступ к ней потерян.",
            _ when low.Contains("not enough rights") || low.Contains("admin") && low.Contains("required") => "Не хватает прав в группе: её должен был создать этот же аккаунт.",
            _ when error is HttpRequestException or TaskCanceledException || error is TdError { Code: >= 500 or <= 0 } => "Нет связи с Telegram. Проверьте интернет; если Telegram у вас заблокирован, включите VPN.",
            _ => text
        };
    }
}
