using System.Collections;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace KeyboardBacklight;

/// <summary>
/// Sets the Lenovo keyboard backlight through Lenovo Vantage's own add-in DLLs (via reflection).
///
/// Usage:
///   KeyboardBacklight                     set Level_1 once and verify
///   KeyboardBacklight --level Level_2     set a different level
///   KeyboardBacklight --watch             stay resident; re-apply after resume/unlock and every 30s
///   KeyboardBacklight --list              just print the current keyboard settings
///
/// Exit codes: 0 = OK, 1 = error, 2 = bad arguments, 3 = set, but read-back did not match.
/// </summary>
internal static class KeyboardBacklight
{
    private const string AddinRoot = @"C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin";
    internal const string SettingKey = "KeyboardBacklightStatus";

    private static int Main(string[] args)
    {
        Options opts;
        try
        {
            opts = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine();
            Console.Error.WriteLine(Options.Usage);
            return 2;
        }

        if (opts.ShowHelp)
        {
            Console.WriteLine(Options.Usage);
            return 0;
        }

        try
        {
            string folder = opts.AddinFolder ?? FindLatestAddinFolder();
            Log($"Using add-in folder: {folder}");

            var keyboard = LenovoKeyboard.Load(folder, opts.RequireSigned);

            if (opts.ListOnly)
            {
                PrintSettings(keyboard);
                return 0;
            }

            return opts.Watch ? RunWatch(keyboard, opts) : RunOnce(keyboard, opts);
        }
        catch (ReflectionTypeLoadException ex)
        {
            Console.Error.WriteLine($"ERROR: could not load types: {ex.Message}");
            foreach (var inner in ex.LoaderExceptions.Where(e => e != null))
                Console.Error.WriteLine($"  - {inner!.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: {ex.GetType().Name}: {ex.Message}");
            if (ex.InnerException != null)
                Console.Error.WriteLine($"  caused by {ex.InnerException.GetType().Name}: {ex.InnerException.Message}");
            return 1;
        }
    }

    // ------------------------------------------------------------------
    // Modes
    // ------------------------------------------------------------------

    private static int RunOnce(LenovoKeyboard keyboard, Options opts)
    {
        Log($"Setting {opts.Level}...");
        object? result = keyboard.SetBacklightLevel(opts.Level);

        Console.WriteLine();
        Console.WriteLine("RESULT:");
        Console.WriteLine(Describe(result));

        Console.WriteLine();
        Console.WriteLine("READ BACK:");
        PrintSettings(keyboard);

        string? actual = keyboard.GetBacklightLevel();
        if (string.Equals(actual, opts.Level, StringComparison.OrdinalIgnoreCase))
        {
            Log($"Verified: backlight is {actual}.");
            return 0;
        }

        Console.Error.WriteLine(
            $"WARNING: requested '{opts.Level}' but the keyboard reports '{actual ?? "(unknown)"}'. " +
            "Your model may use different level names; check the READ BACK output above.");
        return 3;
    }

    private static int RunWatch(LenovoKeyboard keyboard, Options opts)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        // Event handlers only signal; all keyboard calls happen on this thread.
        using var wake = new SemaphoreSlim(0);

        PowerModeChangedEventHandler onPower = (_, e) =>
        {
            if (e.Mode == PowerModes.Resume)
            {
                Log("Resume from sleep detected.");
                wake.Release();
            }
        };

        SessionSwitchEventHandler onSession = (_, e) =>
        {
            if (e.Reason is SessionSwitchReason.SessionUnlock
                or SessionSwitchReason.SessionLogon
                or SessionSwitchReason.ConsoleConnect)
            {
                Log($"Session event: {e.Reason}.");
                wake.Release();
            }
        };

        SystemEvents.PowerModeChanged += onPower;
        SystemEvents.SessionSwitch += onSession;

        try
        {
            Log($"Watching. Target level: {opts.Level}. Re-check every {opts.IntervalSeconds}s. Ctrl+C to quit.");
            SafeEnsure(keyboard, opts.Level);

            while (!cts.IsCancellationRequested)
            {
                bool signalled;
                try
                {
                    signalled = wake.Wait(TimeSpan.FromSeconds(opts.IntervalSeconds), cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (signalled)
                {
                    // Give the embedded controller a moment to settle after resume/unlock,
                    // then swallow any extra signals that piled up.
                    if (cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(3)))
                        break;
                    while (wake.Wait(0)) { }
                }

                SafeEnsure(keyboard, opts.Level);
            }
        }
        finally
        {
            SystemEvents.PowerModeChanged -= onPower;
            SystemEvents.SessionSwitch -= onSession;
        }

        Log("Stopped.");
        return 0;
    }

    /// <summary>Re-applies the level only if the keyboard doesn't already report it.</summary>
    private static void SafeEnsure(LenovoKeyboard keyboard, string level)
    {
        try
        {
            string? current = keyboard.GetBacklightLevel();
            if (string.Equals(current, level, StringComparison.OrdinalIgnoreCase))
                return;

            Log($"Backlight is '{current ?? "(unknown)"}', applying '{level}'...");
            keyboard.SetBacklightLevel(level);

            string? after = keyboard.GetBacklightLevel();
            Log(string.Equals(after, level, StringComparison.OrdinalIgnoreCase)
                ? $"OK, now '{after}'."
                : $"WARNING: still reports '{after ?? "(unknown)"}' after set.");
        }
        catch (Exception ex)
        {
            // Keep the watcher alive; try again on the next tick.
            Log($"ERROR while applying: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static void PrintSettings(LenovoKeyboard keyboard)
    {
        foreach (var (key, value) in keyboard.ReadSettings())
            Console.WriteLine($"Key={key}, Value={value}");
    }

    /// <summary>Picks the highest-versioned add-in folder that contains both required DLLs.</summary>
    private static string FindLatestAddinFolder()
    {
        if (!Directory.Exists(AddinRoot))
            throw new DirectoryNotFoundException(
                $"Lenovo add-in folder not found: {AddinRoot}. Is Lenovo Vantage installed?");

        var candidates = Directory.GetDirectories(AddinRoot)
            .Select(dir => (dir, ok: Version.TryParse(Path.GetFileName(dir), out var v), v))
            .Where(x => x.ok)
            .OrderByDescending(x => x.v)
            .Select(x => x.dir)
            .Where(dir => File.Exists(Path.Combine(dir, LenovoKeyboard.AddinDll))
                          && File.Exists(Path.Combine(dir, LenovoKeyboard.ContractDll)))
            .ToList();

        return candidates.FirstOrDefault()
               ?? throw new FileNotFoundException(
                   $"No versioned folder under {AddinRoot} contains both {LenovoKeyboard.AddinDll} " +
                   $"and {LenovoKeyboard.ContractDll}.");
    }

    /// <summary>Human-readable dump of an arbitrary result object.</summary>
    internal static string Describe(object? value)
    {
        if (value is null) return "(null / void)";

        var type = value.GetType();
        if (type.IsPrimitive || value is string || value is Enum || value is decimal)
            return value.ToString() ?? "";

        var props = type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0)
            .Select(p =>
            {
                try { return $"{p.Name}={p.GetValue(value)}"; }
                catch { return $"{p.Name}=<error>"; }
            })
            .ToList();

        return props.Count > 0
            ? $"{type.Name} {{ {string.Join(", ", props)} }}"
            : value.ToString() ?? type.Name;
    }

    internal static void Log(string message) =>
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
}

/// <summary>Thin, defensive wrapper around Lenovo's IdeaNotebookAgent (reflection only).</summary>
internal sealed class LenovoKeyboard
{
    internal const string AddinDll = "IdeaNotebookAddin.dll";
    internal const string ContractDll = "KeyboardContract.dll";

    private readonly object _agent;
    private readonly MethodInfo _setBacklight;
    private readonly MethodInfo _getSettings;
    private readonly Type _settingType;
    private readonly Type _settingListType;
    private readonly Type _requestType;

    private LenovoKeyboard(Assembly addin, Assembly contract)
    {
        Type agentType = RequireType(addin, "IdeaNotebookAddin.IdeaNotebookAgent");

        MethodInfo getInstance = agentType.GetMethod("GetInstance", BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException(agentType.FullName, "GetInstance");

        _agent = Call(getInstance, null)
            ?? throw new InvalidOperationException("IdeaNotebookAgent.GetInstance() returned null.");

        _setBacklight = agentType.GetMethod("SetBacklightStatus")
            ?? throw new MissingMethodException(agentType.FullName, "SetBacklightStatus");
        _getSettings = agentType.GetMethod("GetKeyboardSettings")
            ?? throw new MissingMethodException(agentType.FullName, "GetKeyboardSettings");

        _settingType = RequireType(contract, "Lenovo.Modern.Contracts.Keyboard.Setting");
        _settingListType = RequireType(contract, "Lenovo.Modern.Contracts.Keyboard.SettingList");
        _requestType = RequireType(contract, "Lenovo.Modern.Contracts.Keyboard.KeyboardSettingsRequest");
    }

    public static LenovoKeyboard Load(string folder, bool requireSigned)
    {
        string addinPath = Path.Combine(folder, AddinDll);
        string contractPath = Path.Combine(folder, ContractDll);

        foreach (string path in new[] { addinPath, contractPath })
        {
            if (!File.Exists(path))
                throw new FileNotFoundException($"Required file not found: {path}", path);
            CheckSignature(path, requireSigned);
        }

        // Resolve the add-ins' own dependencies from the same folder.
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            string? name = new AssemblyName(e.Name).Name;
            if (name is null) return null;
            string candidate = Path.Combine(folder, name + ".dll");
            return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
        };

        Assembly addin = Assembly.LoadFrom(addinPath);
        Assembly contract = Assembly.LoadFrom(contractPath);
        return new LenovoKeyboard(addin, contract);
    }

    /// <summary>Returns the current backlight level (e.g. "Off", "Level_1"), or null if not reported.</summary>
    public string? GetBacklightLevel() =>
        ReadSettings().TryGetValue(KeyboardBacklight.SettingKey, out var value) ? value : null;

    /// <summary>Sets the backlight level and returns whatever the Lenovo API returned.</summary>
    public object? SetBacklightLevel(string level)
    {
        object setting = Activator.CreateInstance(_settingType)!;
        SetProp(setting, "key", KeyboardBacklight.SettingKey);
        SetProp(setting, "value", level);

        PropertyInfo itemsProp = Prop(_settingListType, "Items");
        object items = Activator.CreateInstance(itemsProp.PropertyType)!;
        Method(itemsProp.PropertyType, "Add").Invoke(items, new[] { setting });

        object settingList = Activator.CreateInstance(_settingListType)!;
        itemsProp.SetValue(settingList, items);

        object request = Activator.CreateInstance(_requestType)!;
        SetProp(request, "List", settingList);

        return Call(_setBacklight, _agent, request);
    }

    public Dictionary<string, string?> ReadSettings()
    {
        object response = Call(_getSettings, _agent)
            ?? throw new InvalidOperationException("GetKeyboardSettings returned null.");

        object list = GetProp(response, "List")
            ?? throw new InvalidOperationException("GetKeyboardSettings response has no List.");

        if (GetProp(list, "Items") is not IEnumerable items)
            throw new InvalidOperationException("GetKeyboardSettings response has no Items.");

        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (object item in items)
        {
            string? key = GetProp(item, "key")?.ToString();
            if (key != null)
                result[key] = GetProp(item, "value")?.ToString();
        }
        return result;
    }

    // ---- reflection helpers ------------------------------------------

    private static Type RequireType(Assembly assembly, string name) =>
        assembly.GetType(name)
        ?? throw new TypeLoadException(
            $"Type '{name}' not found in {assembly.GetName().Name}. " +
            "The Lenovo add-in may have changed in a newer version.");

    private static PropertyInfo Prop(Type type, string name) =>
        type.GetProperty(name)
        ?? throw new MissingMemberException(type.FullName, name);

    private static MethodInfo Method(Type type, string name) =>
        type.GetMethod(name)
        ?? throw new MissingMethodException(type.FullName, name);

    private static void SetProp(object target, string name, object? value) =>
        Prop(target.GetType(), name).SetValue(target, value);

    private static object? GetProp(object target, string name) =>
        Prop(target.GetType(), name).GetValue(target);

    /// <summary>
    /// Invokes a method, unwraps TargetInvocationException so the real error surfaces,
    /// and waits on the result if the method turns out to be async.
    /// </summary>
    private static object? Call(MethodInfo method, object? target, params object?[] args)
    {
        try
        {
            object? result = method.Invoke(target, args);

            if (result is Task task)
            {
                task.GetAwaiter().GetResult();
                var taskType = task.GetType();
                result = taskType.IsGenericType ? taskType.GetProperty("Result")?.GetValue(task) : null;
            }

            return result;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw; // unreachable
        }
    }

    // ---- DLL trust check ---------------------------------------------

    /// <summary>
    /// ProgramData is writable by more users than Program Files, so check that the DLL
    /// carries a valid Lenovo Authenticode signature. Warns by default; throws if requireSigned.
    /// </summary>
    private static void CheckSignature(string path, bool requireSigned)
    {
        string? problem = null;
        try
        {
#pragma warning disable SYSLIB0057
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;

            if (!chain.Build(cert))
                problem = "signature certificate chain is not trusted";
            else if (!cert.Subject.Contains("Lenovo", StringComparison.OrdinalIgnoreCase))
                problem = $"signed by '{cert.Subject}', not Lenovo";
        }
        catch (CryptographicException)
        {
            problem = "file is not Authenticode-signed";
        }

        if (problem == null) return;

        string message = $"{Path.GetFileName(path)}: {problem}.";
        if (requireSigned)
            throw new SecurityException(message);

        KeyboardBacklight.Log($"WARNING: {message} (use --require-signed to refuse unsigned DLLs)");
    }
}

internal sealed class Options
{
    public string Level { get; private set; } = "Level_1";
    public bool Watch { get; private set; }
    public bool ListOnly { get; private set; }
    public bool RequireSigned { get; private set; }
    public bool ShowHelp { get; private set; }
    public int IntervalSeconds { get; private set; } = 30;
    public string? AddinFolder { get; private set; }

    public const string Usage = """
        Usage: KeyboardBacklight [options]

          --level <name>      Backlight level to set (default: Level_1). Try Off, Level_1, Level_2.
          --watch             Stay running; re-apply after resume/unlock and when something resets it.
          --interval <sec>    Poll interval in watch mode (default: 30, minimum: 5).
          --list              Print current keyboard settings and exit.
          --addin-dir <path>  Use a specific add-in folder instead of auto-detecting the newest.
          --require-signed    Refuse to load DLLs without a valid Lenovo signature.
          -h, --help          Show this help.
        """;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--level":
                    o.Level = Next(args, ref i, "--level");
                    break;
                case "--watch":
                    o.Watch = true;
                    break;
                case "--list":
                    o.ListOnly = true;
                    break;
                case "--require-signed":
                    o.RequireSigned = true;
                    break;
                case "--interval":
                    if (!int.TryParse(Next(args, ref i, "--interval"), out int sec) || sec < 5)
                        throw new ArgumentException("--interval must be an integer of at least 5.");
                    o.IntervalSeconds = sec;
                    break;
                case "--addin-dir":
                    o.AddinFolder = Next(args, ref i, "--addin-dir");
                    break;
                case "-h" or "--help" or "/?":
                    o.ShowHelp = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown argument: {args[i]}");
            }
        }
        return o;
    }

    private static string Next(string[] args, ref int i, string name) =>
        i + 1 < args.Length
            ? args[++i]
            : throw new ArgumentException($"{name} requires a value.");
}
