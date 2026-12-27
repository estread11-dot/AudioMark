using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AudioMark.Core;

/// <summary>Файл отрезка в «облаке»: группа (один отрезок), имя и версия (размер и время изменения).</summary>
public sealed record CloudFile(string Group, string Name, long Size, long Stamp);

/// <summary>Итог синхронизации.</summary>
/// <param name="Passwords">Пароли к закрытым отрезкам, которые знает компьютер: на телефоне их не придётся вводить.</param>
public sealed record CloudSyncResult(int Downloaded, int Removed, int Total, string Server, string Address, IReadOnlyList<string> Passwords);

/// <summary>Неверный код подключения.</summary>
public sealed class CloudCodeException() : Exception("Код не подходит. Проверьте код в окне «Облако» плеера на компьютере.");

/// <summary>
/// «Внутреннее облако» AudioMark: компьютер раздаёт отрезки своей библиотеки телефону и планшету по домашней сети.
/// Посторонних серверов нет. Всё передаваемое зашифровано AES-256-GCM ключом, полученным из кода подключения;
/// без кода нельзя ни получить список отрезков, ни подделать ответ.
/// </summary>
public static partial class Cloud
{
    public const int Port = 47815;
    internal const string Magic = "AMCLOUD1", Probe = "AMCLOUD?", Reply = "AMCLOUD!";
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // без похожих I, O, 0 и 1

    [GeneratedRegex("^[0-9a-f]{16}$")]
    private static partial Regex GroupRx();

    private static readonly string[] Extensions = [TrackPackage.Extension, ".zip", ".m4a", ".mp3", ".flac", ".wav", ".txt", ".vtt", ".srt"];

    public static string NewCode()
    {
        var s = RandomNumberGenerator.GetString(Alphabet, 12);
        return $"{s[..4]}-{s[4..8]}-{s[8..]}";
    }

    public static string NormalizeCode(string code) => new(code.ToUpperInvariant().Where(Alphabet.Contains).ToArray());

    public static bool IsValidCode(string code) => NormalizeCode(code).Length == 12;

    private const string PairingPrefix = "audiomark://cloud?";

    /// <summary>Текст QR-кода, по которому телефон подключается без набора: код и адреса компьютера.</summary>
    public static string PairingLink(string code, IEnumerable<string> addresses, int port = Port) =>
        $"{PairingPrefix}code={NormalizeCode(code)}&at={string.Join(',', addresses.Select(a => a + ":" + port))}";

    /// <summary>
    /// Разбирает QR-код: код возвращается в виде XXXX-XXXX-XXXX, адреса — через запятую.
    /// Берутся только адреса домашней сети: чужой QR-код не должен увести приложение на сервер в интернете.
    /// </summary>
    public static bool TryParsePairing(string? link, out string code, out string addresses)
    {
        code = addresses = "";
        if (link is null || !link.StartsWith(PairingPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        var fields = new Dictionary<string, string>();
        foreach (var part in link[PairingPrefix.Length..].Split('&'))
            if (part.Split('=', 2) is [var key, var value]) fields[key] = value;
        if (!fields.TryGetValue("code", out var raw) || !IsValidCode(raw)) return false;
        var plain = NormalizeCode(raw);
        code = $"{plain[..4]}-{plain[4..8]}-{plain[8..]}";
        addresses = string.Join(", ", fields.GetValueOrDefault("at", "").Split(',').Where(IsHomeAddress).Take(4));
        return true;
    }

    private static bool IsHomeAddress(string address)
    {
        if (!IPEndPoint.TryParse(address, out var ep) || ep.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ep.Address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
               || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    internal static byte[] MasterKey(string code) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.ASCII.GetBytes(NormalizeCode(code)), "AudioMark.Cloud.v1"u8.ToArray(), 200_000, HashAlgorithmName.SHA256, 32);

    /// <summary>Файлы всех отрезков библиотеки: что раздавать и где это лежит на диске.</summary>
    public static Dictionary<CloudFile, string> Catalog(IEnumerable<TrackItem> tracks)
    {
        var result = new Dictionary<CloudFile, string>();
        foreach (var t in tracks)
        {
            string group = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(t.AudioPath.ToLowerInvariant())))[..16].ToLowerInvariant();
            foreach (var path in t.Files)
            {
                var info = new FileInfo(path);
                if (info.Exists) result[new CloudFile(group, info.Name, info.Length, info.LastWriteTimeUtc.Ticks)] = info.FullName;
            }
        }
        return result;
    }

    /// <summary>Принимаются только имена обычных файлов отрезков: чужой ответ не может записать файл за пределами папки.</summary>
    internal static bool IsSafe(CloudFile f) =>
        f.Size >= 0 && GroupRx().IsMatch(f.Group) && f.Name.Length is > 0 and < 200
        && f.Name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0']) < 0 && !f.Name.StartsWith('.')
        && Extensions.Contains(Path.GetExtension(f.Name).ToLowerInvariant());
}

/// <summary>Зашифрованные кадры поверх TCP: [длина][шифртекст][метка]. У каждого направления свой ключ и счётчик.</summary>
internal sealed class CloudChannel(Stream stream, byte[] sendKey, byte[] receiveKey) : IDisposable
{
    public const int Chunk = 256 * 1024;
    private readonly AesGcm _send = new(sendKey, 16), _receive = new(receiveKey, 16);
    private ulong _sent, _received;

    public static CloudChannel Create(Stream stream, byte[] master, byte[] clientNonce, byte[] serverNonce, bool server)
    {
        byte[] salt = [.. clientNonce, .. serverNonce];
        var toServer = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32, salt, "client-to-server"u8.ToArray());
        var toClient = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32, salt, "server-to-client"u8.ToArray());
        return new CloudChannel(stream, server ? toClient : toServer, server ? toServer : toClient);
    }

    private static byte[] Nonce(ulong counter)
    {
        var n = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(n.AsSpan(4), counter);
        return n;
    }

    public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var frame = new byte[4 + data.Length + 16];
        BinaryPrimitives.WriteInt32BigEndian(frame, data.Length);
        _send.Encrypt(Nonce(_sent++), data.Span, frame.AsSpan(4, data.Length), frame.AsSpan(4 + data.Length, 16));
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
    }

    public Task SendJsonAsync<T>(T value, CancellationToken ct) => SendAsync(JsonSerializer.SerializeToUtf8Bytes(value), ct);

    public async Task<byte[]> ReceiveAsync(CancellationToken ct)
    {
        var head = new byte[4];
        await stream.ReadExactlyAsync(head, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(head);
        if (length is < 0 or > 8 * 1024 * 1024) throw new InvalidDataException("Неверный размер сообщения.");
        var body = new byte[length + 16];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        var plain = new byte[length];
        _receive.Decrypt(Nonce(_received++), body.AsSpan(0, length), body.AsSpan(length, 16), plain);
        return plain;
    }

    public async Task<T> ReceiveJsonAsync<T>(CancellationToken ct) =>
        JsonSerializer.Deserialize<T>(await ReceiveAsync(ct).ConfigureAwait(false)) ?? throw new InvalidDataException("Пустое сообщение.");

    public void Dispose()
    {
        _send.Dispose();
        _receive.Dispose();
    }
}

internal sealed record CloudRequest(string Cmd, string? Group = null, string? Name = null);
internal sealed record CloudHello(string Server);
internal sealed record CloudList(List<CloudFile> Files, List<string>? Passwords = null);
internal sealed record CloudHeader(long Size);

/// <summary>Сервер на компьютере: раздаёт файлы библиотеки тем, кто знает код.</summary>
public sealed class CloudServer(Func<IEnumerable<TrackItem>> library, string code, int port = Cloud.Port, bool discoverable = true, IPAddress? bind = null, Func<IReadOnlyList<string>>? passwords = null) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(8);
    private TcpListener? _listener;
    private UdpClient? _udp;
    private byte[] _master = [];

    /// <summary>Что происходит: кто подключился, сколько файлов забрал.</summary>
    public event Action<string>? Log;

    public int Port { get; private set; } = port;

    /// <summary>Открывает порт. Бросает <see cref="SocketException"/>, если он занят.</summary>
    public void Start()
    {
        _master = Cloud.MasterKey(code);
        _listener = new TcpListener(bind ?? IPAddress.Any, Port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
        if (!discoverable) return;
        try
        {
            _udp = new UdpClient(new IPEndPoint(bind ?? IPAddress.Any, Port));
            _ = AnswerProbesAsync(_udp);
        }
        catch (SocketException) { Log?.Invoke("Автопоиск недоступен: введите на телефоне адрес вручную."); }
    }

    private async Task AnswerProbesAsync(UdpClient udp)
    {
        var reply = Encoding.ASCII.GetBytes(Cloud.Reply + Port);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var probe = await udp.ReceiveAsync(_stop.Token).ConfigureAwait(false);
                if (Encoding.ASCII.GetString(probe.Buffer) == Cloud.Probe)
                    await udp.SendAsync(reply, probe.RemoteEndPoint, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { /* чужой пакет или отключившийся адресат */ }
        }
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { return; }
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        if (!await _slots.WaitAsync(0).ConfigureAwait(false)) return;
        string who = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "устройство";
        int sent = 0;
        bool joined = false;
        try
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            CancellationToken Next() { idle.CancelAfter(TimeSpan.FromSeconds(60)); return idle.Token; }
            var stream = client.GetStream();
            var hello = new byte[Cloud.Magic.Length + 16];
            await stream.ReadExactlyAsync(hello, Next()).ConfigureAwait(false);
            if (Encoding.ASCII.GetString(hello, 0, Cloud.Magic.Length) != Cloud.Magic) return;
            var serverNonce = RandomNumberGenerator.GetBytes(16);
            await stream.WriteAsync(serverNonce, Next()).ConfigureAwait(false);
            using var channel = CloudChannel.Create(stream, _master, hello[Cloud.Magic.Length..], serverNonce, server: true);
            await channel.ReceiveJsonAsync<CloudRequest>(Next()).ConfigureAwait(false); // не расшифровалось — неверный код
            await channel.SendJsonAsync(new CloudHello(Environment.MachineName), Next()).ConfigureAwait(false);
            joined = true;
            Log?.Invoke($"Подключилось устройство {who}.");

            Dictionary<CloudFile, string> catalog = [];
            while (true)
            {
                var request = await channel.ReceiveJsonAsync<CloudRequest>(Next()).ConfigureAwait(false);
                if (request.Cmd == "list")
                {
                    catalog = Cloud.Catalog(library());
                    await channel.SendJsonAsync(new CloudList([.. catalog.Keys], passwords?.Invoke().ToList()), Next()).ConfigureAwait(false);
                }
                else if (request.Cmd == "get")
                {
                    // отдаётся только то, что есть в составленном списке: путь от клиента не принимается
                    var entry = catalog.FirstOrDefault(p => p.Key.Group == request.Group && p.Key.Name == request.Name);
                    if (entry.Value is null || !File.Exists(entry.Value))
                    {
                        await channel.SendJsonAsync(new CloudHeader(-1), Next()).ConfigureAwait(false);
                        continue;
                    }
                    await using var file = new FileStream(entry.Value, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, CloudChannel.Chunk, true);
                    long left = file.Length;
                    await channel.SendJsonAsync(new CloudHeader(left), Next()).ConfigureAwait(false);
                    var buffer = new byte[CloudChannel.Chunk];
                    while (left > 0)
                    {
                        int n = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), Next()).ConfigureAwait(false);
                        if (n == 0) return; // файл изменился на ходу — клиент повторит позже
                        await channel.SendAsync(buffer.AsMemory(0, n), Next()).ConfigureAwait(false);
                        left -= n;
                    }
                    sent++;
                }
                else break;
            }
            Log?.Invoke(sent > 0 ? $"{who}: отправлено файлов — {sent}." : $"{who}: всё уже актуально.");
        }
        catch (AuthenticationTagMismatchException)
        {
            Log?.Invoke($"Отклонено подключение {who}: неверный код.");
            await Task.Delay(1000).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            if (joined) Log?.Invoke($"{who}: связь прервалась.");
        }
        finally { _slots.Release(); }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener?.Stop();
        _udp?.Dispose();
    }
}

/// <summary>Клиент на телефоне и планшете: делает папку зеркалом библиотеки компьютера.</summary>
public static class CloudClient
{
    private const string Index = "index.json";

    /// <summary>Ищет компьютеры с включённым облаком в домашней сети.</summary>
    public static async Task<List<IPEndPoint>> DiscoverAsync(int port, TimeSpan wait, CancellationToken ct)
    {
        var found = new List<IPEndPoint>();
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        try
        {
            udp.EnableBroadcast = true;
            await udp.SendAsync(Encoding.ASCII.GetBytes(Cloud.Probe), new IPEndPoint(IPAddress.Broadcast, port), timeout.Token).ConfigureAwait(false);
            while (true)
            {
                var r = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                var text = Encoding.ASCII.GetString(r.Buffer);
                if (text.StartsWith(Cloud.Reply, StringComparison.Ordinal) && int.TryParse(text.AsSpan(Cloud.Reply.Length), out int tcp) && tcp is > 0 and < 65536)
                {
                    found.Add(new IPEndPoint(r.RemoteEndPoint.Address, tcp));
                    timeout.CancelAfter(TimeSpan.FromMilliseconds(300)); // ещё чуть-чуть на случай второго компьютера
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* время поиска вышло */ }
        catch (SocketException) { /* рассылка запрещена в этой сети — остаётся адрес вручную */ }
        return found;
    }

    /// <summary>Адрес «192.168.1.5» или «192.168.1.5:47815».</summary>
    private static IPEndPoint? Parse(string? address, int port)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        address = address.Trim();
        if (IPEndPoint.TryParse(address, out var ep) && ep.AddressFamily == AddressFamily.InterNetwork)
            return ep.Port == 0 ? new IPEndPoint(ep.Address, port) : ep;
        return null;
    }

    /// <summary>
    /// Синхронизирует <paramref name="folder"/> с компьютером: докачивает новое и изменённое, убирает удалённое.
    /// Папка целиком принадлежит синхронизации — ничего своего пользователь в ней не держит.
    /// </summary>
    /// <param name="address">Известный адрес компьютера (или несколько через запятую); если там никого нет, компьютер ищется в сети.</param>
    public static async Task<CloudSyncResult> SyncAsync(string code, string? address, string folder, IProgress<string>? progress,
        CancellationToken ct, int port = Cloud.Port)
    {
        if (!Cloud.IsValidCode(code)) throw new CloudCodeException();
        var master = Cloud.MasterKey(code);
        var tried = new HashSet<IPEndPoint>();
        bool wrongCode = false;
        progress?.Report("Ищу компьютер…");
        async Task<CloudSyncResult?> Try(IPEndPoint ep)
        {
            if (!tried.Add(ep)) return null;
            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(TimeSpan.FromSeconds(4));
            try { await tcp.ConnectAsync(ep, connect.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is SocketException || ex is OperationCanceledException && !ct.IsCancellationRequested) { return null; }
            try { return await SyncOverAsync(tcp, ep, master, folder, progress, ct).ConfigureAwait(false); }
            catch (CloudCodeException) { wrongCode = true; return null; }
        }

        foreach (var one in (address ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries))
            if (Parse(one, port) is { } known && await Try(known).ConfigureAwait(false) is { } direct) return direct;
        foreach (var ep in await DiscoverAsync(port, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false))
            if (await Try(ep).ConfigureAwait(false) is { } result) return result;
        if (wrongCode) throw new CloudCodeException();
        throw new IOException("Компьютер не найден. Проверьте: на компьютере открыт плеер AudioMark и включено облако; телефон в той же сети Wi‑Fi; VPN выключен или пускает в локальную сеть.");
    }

    private static async Task<CloudSyncResult> SyncOverAsync(TcpClient tcp, IPEndPoint ep, byte[] master, string folder,
        IProgress<string>? progress, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken Next() { idle.CancelAfter(TimeSpan.FromSeconds(30)); return idle.Token; }
        var stream = tcp.GetStream();
        var clientNonce = RandomNumberGenerator.GetBytes(16);
        byte[] first = [.. Encoding.ASCII.GetBytes(Cloud.Magic), .. clientNonce];
        await stream.WriteAsync(first, Next()).ConfigureAwait(false);
        var serverNonce = new byte[16];
        await stream.ReadExactlyAsync(serverNonce, Next()).ConfigureAwait(false);
        using var channel = CloudChannel.Create(stream, master, clientNonce, serverNonce, server: false);
        CloudHello hello;
        try
        {
            await channel.SendJsonAsync(new CloudRequest("hello"), Next()).ConfigureAwait(false);
            hello = await channel.ReceiveJsonAsync<CloudHello>(Next()).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is EndOfStreamException or AuthenticationTagMismatchException || ex is IOException { InnerException: SocketException })
        {
            throw new CloudCodeException(); // с чужим кодом сервер разрывает связь, не отвечая
        }

        await channel.SendJsonAsync(new CloudRequest("list"), Next()).ConfigureAwait(false);
        var listing = await channel.ReceiveJsonAsync<CloudList>(Next()).ConfigureAwait(false);
        var files = listing.Files.Where(Cloud.IsSafe).ToList();
        // пароли приходят тем же зашифрованным соединением, что и файлы; прежние версии их не присылают
        var passwords = (listing.Passwords ?? []).Where(p => TrackPassword.Problem(p) is null).Take(100).ToList();

        Directory.CreateDirectory(folder);
        string indexPath = Path.Combine(folder, Index);
        var have = ReadIndex(indexPath);
        static string Key(CloudFile f) => f.Group + "/" + f.Name;
        string PathOf(CloudFile f) => Path.Combine(folder, f.Group, f.Name);
        var need = files.Where(f => !(have.TryGetValue(Key(f), out var v) && v.Size == f.Size && v.Stamp == f.Stamp
                                      && new FileInfo(PathOf(f)) is { Exists: true } i && i.Length == f.Size)).ToList();

        int done = 0;
        foreach (var f in need)
        {
            progress?.Report($"Скачиваю {done + 1} из {need.Count}: {Path.GetFileNameWithoutExtension(f.Name)}");
            await channel.SendJsonAsync(new CloudRequest("get", f.Group, f.Name), Next()).ConfigureAwait(false);
            long size = (await channel.ReceiveJsonAsync<CloudHeader>(Next()).ConfigureAwait(false)).Size;
            if (size < 0) continue; // файл успели убрать на компьютере
            Directory.CreateDirectory(Path.Combine(folder, f.Group));
            string part = PathOf(f) + ".part";
            await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write))
            {
                for (long got = 0; got < size;)
                {
                    var chunk = await channel.ReceiveAsync(Next()).ConfigureAwait(false);
                    if (chunk.Length == 0 || got + chunk.Length > size) throw new InvalidDataException("Неверная передача файла.");
                    await target.WriteAsync(chunk, ct).ConfigureAwait(false);
                    got += chunk.Length;
                }
            }
            File.Move(part, PathOf(f), true);
            have[Key(f)] = new Entry(f.Size, f.Stamp);
            WriteIndex(indexPath, have);
            done++;
        }
        await channel.SendJsonAsync(new CloudRequest("bye"), Next()).ConfigureAwait(false);

        // убираем то, чего на компьютере больше нет; пустой список не считается приказом всё стереть
        int removed = 0;
        if (files.Count > 0)
        {
            var keep = files.Select(PathOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToList())
                if (!keep.Contains(path) && path != indexPath) { File.Delete(path); removed++; }
            foreach (var dir in Directory.EnumerateDirectories(folder).ToList())
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            var keys = files.Select(Key).ToHashSet();
            foreach (var gone in have.Keys.Where(k => !keys.Contains(k)).ToList()) have.Remove(gone);
            WriteIndex(indexPath, have);
        }
        return new CloudSyncResult(done, removed, files.Count, hello.Server, ep.Port == Cloud.Port ? ep.Address.ToString() : ep.ToString(), passwords);
    }

    private sealed record Entry(long Size, long Stamp);

    private static Dictionary<string, Entry> ReadIndex(string path)
    {
        try { if (File.Exists(path)) return JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path)) ?? []; }
        catch (Exception ex) when (ex is IOException or JsonException) { /* будет скачано заново */ }
        return [];
    }

    private static void WriteIndex(string path, Dictionary<string, Entry> index) => File.WriteAllText(path, JsonSerializer.Serialize(index));
}
