using System.Runtime.InteropServices;
using AudioMark.Core.Telegram;

namespace AudioMark.App;

/// <summary>Настоящая TDLib из файла tdjson.dll.</summary>
public sealed partial class TdLibrary : ITdTransport
{
    static TdLibrary()
    {
        // В журнал библиотеки попадают номера телефонов и названия чатов, поэтому он выключен.
        Execute("""{"@type":"setLogStream","log_stream":{"@type":"logStreamEmpty"}}""");
        Execute("""{"@type":"setLogVerbosityLevel","new_verbosity_level":0}""");
    }

    public int Open() => td_create_client_id();

    public void Send(int client, string request) => td_send(client, request);

    // Указатель живёт только до следующего вызова, поэтому строку копируем сразу.
    public string? Receive(double timeoutSeconds) => Marshal.PtrToStringUTF8(td_receive(timeoutSeconds));

    private static void Execute(string request) => td_execute(request);

    [LibraryImport("tdjson")]
    private static partial int td_create_client_id();

    [LibraryImport("tdjson", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void td_send(int client, string request);

    [LibraryImport("tdjson")]
    private static partial nint td_receive(double timeout);

    [LibraryImport("tdjson", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint td_execute(string request);
}
