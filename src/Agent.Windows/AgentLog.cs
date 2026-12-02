namespace AvantRD.Agent.Windows;

// Diagnostic log file (new file on every start). Each line is written to disk immediately, so it survives a crash.
// One file per mode: AvantRD-Agent.log, -Install.log, -Service.log, -Helper.log.
// Debug: next to the exe. Release: %TEMP% (for SYSTEM: C:\Windows\SystemTemp or C:\Windows\Temp).
internal static class AgentLog
{
    private static readonly object Gate = new();

#if DEBUG
    private static readonly string Folder = AppContext.BaseDirectory;
#else
    private static readonly string Folder = Path.GetTempPath();
#endif

    public static string FilePath { get; private set; } = Path.Combine(Folder, "AvantRD-Agent.log");

    public static void Start(string name)
    {
        FilePath = Path.Combine(Folder, "AvantRD-" + name + ".log");
        try
        {
            File.WriteAllText(FilePath, "");
        }
        catch
        {
            // logging is best effort
        }

        Write($"{name} started. Version {typeof(AgentLog).Assembly.GetName().Version}. User {Environment.UserName}.");
    }

    public static void Write(string text)
    {
        var line = DateTime.Now.ToString("HH:mm:ss.fff") + "  [" + Environment.CurrentManagedThreadId + "] " + text + Environment.NewLine;
        lock (Gate)
        {
            try
            {
                File.AppendAllText(FilePath, line);
            }
            catch
            {
                // logging is best effort
            }
        }
    }
}
