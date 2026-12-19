using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace Argus.Mcp;

/// <summary>
/// `argus install-service` / `argus uninstall-service`: a Scheduled Task of the current user that starts
/// `argus --http --background` when that user signs in, inside their own interactive session (InteractiveToken,
/// least privilege, no stored password). Not a Windows service on purpose: services run in session 0, which has no
/// desktop to see or drive.
/// Task Scheduler scripting objects: https://learn.microsoft.com/en-us/windows/win32/taskschd/taskfolder-registertask
/// Task XML: https://learn.microsoft.com/en-us/windows/win32/taskschd/task-scheduler-schema
/// </summary>
internal static class HttpService
{
    private const string Usage =
        "argus install-service [--port N] [--token-file <path>]\n" +
        "  Starts `argus --http` in the background every time you sign in to Windows (a Scheduled Task of this user).\n" +
        "argus uninstall-service\n" +
        "  Stops that daemon and removes the task.";

    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const int TaskCreateOrUpdate = 6, TaskLogonInteractiveToken = 3, TaskStateRunning = 4;
    private const int FileNotFound = unchecked((int)0x80070002);

    /// <summary>One task per Windows user in the root task folder. ARGUS_SERVICE_TASK renames it (tests only).</summary>
    public static string TaskName =>
        Environment.GetEnvironmentVariable("ARGUS_SERVICE_TASK") is { Length: > 0 } name ? name : $"Argus HTTP ({Environment.UserName})";

    /// <summary>What the registered task runs, read back from Task Scheduler.</summary>
    public sealed record Registered(string Name, string Command, string Arguments, bool Enabled, bool Running, int Port, string TokenFile);

    public static int Install(string[] args, string? configPath)
    {
        int port = 8377;
        string? tokenFile = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out int p) && p is > 0 and < 65536: port = p; i++; break;
                case "--token-file" when i + 1 < args.Length: tokenFile = args[++i]; break;
                case "--help" or "-h": Console.Out.WriteLine(Usage); return 0;
                default: Console.Error.WriteLine($"argus install-service: unexpected argument {args[i]}\n{Usage}"); return 2;
            }
        }
        string exe = Environment.ProcessPath ?? "";
        if (!Path.GetFileName(exe).Equals("argus.exe", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("argus install-service: run it from argus.exe (not through dotnet), so the task can start that exe.");
            return 2;
        }

        string tokenPath = Path.GetFullPath(tokenFile ?? HttpToken.DefaultPath);
        HttpToken.LoadOrCreate(tokenPath);
        var argv = new List<string> { "--http", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--background" };
        if (tokenFile != null) { argv.Add("--token-file"); argv.Add(tokenPath); }
        if (configPath != null) { argv.Add("--config"); argv.Add(Path.GetFullPath(configPath)); }

        string xml = Build(exe, string.Join(' ', argv.Select(Quote)), port);
        dynamic root = Root();
        root.RegisterTask(TaskName, xml, TaskCreateOrUpdate, null, null, TaskLogonInteractiveToken, null);

        Console.Out.WriteLine($"Scheduled Task \"{TaskName}\" registered: it starts Argus over HTTP on http://127.0.0.1:{port}/mcp when you sign in.");
        Console.Out.WriteLine($"  runs:   \"{exe}\" {string.Join(' ', argv.Select(Quote))}");
        Console.Out.WriteLine($"  token:  {tokenPath} (only your Windows account can read it; `argus http-token` prints it)");
        Console.Out.WriteLine($"  start it now without signing out:  schtasks /Run /TN \"{TaskName}\"");
        Console.Out.WriteLine("  remove it:  argus uninstall-service");
        return 0;
    }

    public static int Uninstall(string[] args)
    {
        if (args.Length > 0)
        {
            if (args[0] is "--help" or "-h") { Console.Out.WriteLine(Usage); return 0; }
            Console.Error.WriteLine($"argus uninstall-service: unexpected argument {args[0]}\n{Usage}");
            return 2;
        }
        dynamic root = Root();
        dynamic? task = Find(root);
        if (task == null)
        {
            Console.Out.WriteLine($"Scheduled Task \"{TaskName}\" is not registered; nothing to remove.");
            return 0;
        }
        bool running = (int)task.State == TaskStateRunning;
        // The daemon is the task's own process, so stopping the task stops it (TerminateProcess; the OS drops its hooks).
        if (running) task.Stop(0);
        root.DeleteTask(TaskName, 0);
        Console.Out.WriteLine(running
            ? $"Stopped the running daemon and removed the Scheduled Task \"{TaskName}\"."
            : $"Removed the Scheduled Task \"{TaskName}\".");
        Console.Out.WriteLine("The token file stays; delete it to get a new token next time.");
        return 0;
    }

    /// <summary>The registered task, or null when there is none.</summary>
    public static Registered? Query()
    {
        dynamic? task = Find(Root());
        if (task == null) return null;
        var doc = XDocument.Parse((string)task.Xml);
        var exec = doc.Descendants(Ns + "Exec").FirstOrDefault();
        string command = exec?.Element(Ns + "Command")?.Value ?? "";
        string arguments = exec?.Element(Ns + "Arguments")?.Value ?? "";
        var argv = Split(arguments);
        int at = argv.IndexOf("--port");
        int port = at >= 0 && at + 1 < argv.Count && int.TryParse(argv[at + 1], out int p) ? p : 8377;
        at = argv.IndexOf("--token-file");
        string token = at >= 0 && at + 1 < argv.Count ? argv[at + 1] : HttpToken.DefaultPath;
        return new Registered(TaskName, command, arguments, (bool)task.Enabled, (int)task.State == TaskStateRunning, port, token);
    }

    private static dynamic Root()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service.GetFolder("\\");
    }

    private static dynamic? Find(dynamic root)
    {
        // The interop layer turns 0x80070002 into FileNotFoundException, not COMException: match the HRESULT itself.
        try { return root.GetTask(TaskName); }
        catch (Exception e) when (e.HResult == FileNotFound) { return null; }
    }

    private static string Build(string exe, string arguments, int port)
    {
        var me = WindowsIdentity.GetCurrent();
        XElement E(string name, params object[] content) => new(Ns + name, content);
        var task = E("Task", new XAttribute("version", "1.2"),
            E("RegistrationInfo",
                E("Author", "Argus"),
                E("Description", $"Argus MCP server over HTTP on 127.0.0.1:{port} for {me.Name}. Clients need the bearer token (argus http-token). Remove with: argus uninstall-service")),
            E("Triggers",
                E("LogonTrigger", E("Enabled", "true"), E("UserId", me.Name))),
            E("Principals",
                E("Principal", new XAttribute("id", "Author"),
                    E("UserId", me.User!.Value),
                    E("LogonType", "InteractiveToken"),
                    E("RunLevel", "LeastPrivilege"))),
            E("Settings",
                E("MultipleInstancesPolicy", "IgnoreNew"),
                E("DisallowStartIfOnBatteries", "false"),
                E("StopIfGoingOnBatteries", "false"),
                E("AllowHardTerminate", "true"),
                E("StartWhenAvailable", "false"),
                E("RunOnlyIfNetworkAvailable", "false"),
                E("IdleSettings", E("StopOnIdleEnd", "false"), E("RestartOnIdle", "false")),
                E("AllowStartOnDemand", "true"),
                E("Enabled", "true"),
                E("Hidden", "false"),
                E("RunOnlyIfIdle", "false"),
                E("WakeToRun", "false"),
                // PT0S: no time limit (the default would stop the daemon after 72 hours).
                E("ExecutionTimeLimit", "PT0S"),
                // 4: normal process priority, as when a client starts Argus (the default 7 is below normal).
                E("Priority", "4")),
            E("Actions", new XAttribute("Context", "Author"),
                E("Exec",
                    E("Command", exe),
                    E("Arguments", arguments),
                    E("WorkingDirectory", Path.GetDirectoryName(exe)!))));
        return new XDocument(task).ToString();
    }

    /// <summary>Quote one argument for CommandLineToArgvW / the .NET runtime's parser.</summary>
    private static string Quote(string arg)
    {
        if (arg.Length > 0 && !arg.Any(ch => ch is ' ' or '\t' or '"')) return arg;
        var sb = new StringBuilder("\"");
        int slashes = 0;
        foreach (char ch in arg)
        {
            if (ch == '\\') { slashes++; continue; }
            if (ch == '"') sb.Append('\\', slashes * 2 + 1).Append('"');
            else sb.Append('\\', slashes).Append(ch);
            slashes = 0;
        }
        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }

    /// <summary>The inverse of <see cref="Quote"/> for the arguments this class writes.</summary>
    private static List<string> Split(string line)
    {
        var list = new List<string>();
        var cur = new StringBuilder();
        bool quoted = false, any = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '\\')
            {
                int n = 0;
                while (i < line.Length && line[i] == '\\') { n++; i++; }
                if (i < line.Length && line[i] == '"') { cur.Append('\\', n / 2); if (n % 2 == 1) cur.Append('"'); else i--; }
                else { cur.Append('\\', n); i--; }
                any = true;
            }
            else if (ch == '"') { quoted = !quoted; any = true; }
            else if (ch is ' ' or '\t' && !quoted) { if (any) list.Add(cur.ToString()); cur.Clear(); any = false; }
            else { cur.Append(ch); any = true; }
        }
        if (any) list.Add(cur.ToString());
        return list;
    }
}
