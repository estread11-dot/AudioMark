using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace AudioMark.App;

/// <summary>
/// Двойной щелчок по файлу при открытом плеере не запускает второй: путь передаётся уже открытому.
/// </summary>
public sealed class SingleInstance
{
    private readonly string _name;
    private readonly Mutex _mutex;

    /// <summary>Этот запуск — первый: он и принимает файлы от следующих.</summary>
    public bool IsFirst { get; }

    /// <param name="suffix">Отличает служебные запуски на тестовых файлах от обычного плеера пользователя.</param>
    public SingleInstance(string suffix = "")
    {
        _name = $"AudioMark.Player.{Environment.UserName}{suffix}";
        _mutex = new Mutex(true, _name, out bool first);
        IsFirst = first;
    }

    /// <summary>Отдаёт путь открытому плееру. False — не удалось, файл надо открыть здесь.</summary>
    public bool Send(string path)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", _name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(3000);
            AllowSetForegroundWindow(-1); // открытому плееру разрешается выйти вперёд
            pipe.Write(Encoding.UTF8.GetBytes(path));
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Принимает пути от следующих запусков, пока программа открыта.</summary>
    public void Listen(Action<string> open) => _ = Task.Run(async () =>
    {
        while (true)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(_name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync();
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                string path = await reader.ReadToEndAsync();
                if (path.Length > 0) open(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
        }
    });

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
