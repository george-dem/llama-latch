using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace Latch;

/// <param name="Launched">The exact file (or folder, for a module) that was started; empty if unknown.</param>
public record Identity(string Key, string Name, string Path, string Launched = "");

/// <summary>Turns a process into "an app". Everything inside one project folder is one app, so
/// two Python programs are told apart although both are pythonw.exe.</summary>
static partial class AppIdentity
{
    public static readonly Identity Unknown = new("unknown", "Unknown program", "Windows couldn't say which program this was");

    static volatile string[] Roots = [];

    /// <summary>Folders you keep projects in: every folder inside one is a single app.</summary>
    public static void SetProjectFolders(IEnumerable<string> folders) =>
        Roots = [.. folders.Select(f => f.TrimEnd('\\')).Where(f => f.Length > 0).OrderByDescending(f => f.Length)];     // the most specific first

    [GeneratedRegex(@"^(pythonw?[\d.]*|pyw?|node|bun|deno|javaw?|ruby|perl|powershell|pwsh)$", RegexOptions.IgnoreCase)]
    private static partial Regex Interpreter();
    [GeneratedRegex(@"\\(app-|v|version-)?\d+(\.\d+)+[^\\]*(?=\\)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionFolder();
    [GeneratedRegex(@"^(.*?)\\\.?v?env\\", RegexOptions.IgnoreCase)]
    private static partial Regex VenvBase();

    [GeneratedRegex(@"\\[0-9a-f]{16,}(?=\\)", RegexOptions.IgnoreCase)]
    private static partial Regex HashFolder();
    static readonly string LocalData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static Identity Project(string folder) => new("project:" + folder.ToLowerInvariant(), System.IO.Path.GetFileName(folder), folder);

    public static Identity FromPid(int pid, int depth = 0)
    {
        var p = Native.Inspect(pid);
        return p is null || p.Exe.Length == 0 ? Unknown : From(p, depth);
    }

    public static Identity From(Native.ProcInfo p, int depth = 0)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(p.Exe);
        if (!Interpreter().IsMatch(stem)) return (ProjectOf(p.Exe) ?? Exe(p.Exe)) with { Launched = p.Exe };

        var (script, module, inline) = Target(p.Args);
        // helper processes (multiprocessing and "-c" snippets) belong to whatever started them
        if (inline && depth < 4 && Native.Inspect(p.Parent) is { } parent
            && Interpreter().IsMatch(System.IO.Path.GetFileNameWithoutExtension(parent.Exe)))
            return From(parent, depth + 1);

        var argv0 = p.Args.Length > 0 ? Full(p.Args[0], p.Cwd) : null;
        var file = script is null ? null : Full(script, p.Cwd);
        var launched = file ?? (module is null ? null : p.Cwd?.TrimEnd('\\')) ?? p.Exe;
        // the working folder only counts when no script is named: a script run from inside a project isn't that project
        foreach (var candidate in new[] { file, argv0, p.Exe, file is null ? p.Cwd : null })
            if (candidate is not null && ProjectOf(candidate) is { } project) return project with { Launched = launched };

        if (file is not null)
            return new("script:" + HashFolder().Replace(file, @"\*").ToLowerInvariant(),
                $"{System.IO.Path.GetFileName(file)} ({System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(file))})", file, launched);
        if (module is not null)
        {
            var home = argv0 is not null && VenvBase().Match(argv0) is { Success: true } m ? m.Groups[1].Value : (p.Cwd ?? "").TrimEnd('\\');
            return new($"module:{home.ToLowerInvariant()}|{module}", $"{module} ({System.IO.Path.GetFileName(home)})", home, launched);
        }
        return Exe(p.Exe) with { Launched = launched };
    }

    /// <summary>What an interpreter is running: a script, a module (-m), or a snippet (-c / -e).</summary>
    static (string? script, string? module, bool inline) Target(string[] args)
    {
        for (int i = 1; i < args.Length; i++)
        {
            var a = args[i];
            if (a is "-m" && i + 1 < args.Length) return (null, args[i + 1], false);
            if (a is "-jar" or "-File" or "-file" && i + 1 < args.Length) return (args[i + 1], null, false);
            if (a is "-c" or "-e" or "--eval" or "-Command") return (null, null, true);
            if (a is "-X" or "-W" or "-r" or "--require" or "-cp" or "-classpath" or "-ExecutionPolicy") { i++; continue; }
            if (a is "run" || a.StartsWith('-')) continue;
            return (a, null, false);
        }
        return (null, null, false);
    }

    static string? Full(string path, string? cwd)
    {
        try
        {
            if (System.IO.Path.IsPathFullyQualified(path)) return System.IO.Path.GetFullPath(path);
            return cwd is null ? null : System.IO.Path.GetFullPath(path, cwd);
        }
        catch { return null; }
    }

    static Identity? ProjectOf(string path)
    {
        foreach (var root in Roots)
        {
            if (!path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) continue;
            var first = path[(root.Length + 1)..].Split('\\')[0];
            if (first.Length == 0) continue;
            var folder = System.IO.Path.Combine(root, first);
            if (Directory.Exists(folder) && !Roots.Contains(folder, StringComparer.OrdinalIgnoreCase)) return Project(folder);
        }
        // a project that runs from its own AppData folder (some unpack themselves there) is still that project
        if (path.StartsWith(LocalData + "\\", StringComparison.OrdinalIgnoreCase))
        {
            var name = path[(LocalData.Length + 1)..].Split('\\')[0];
            foreach (var root in Roots)
                if (name.Length > 0 && Directory.Exists(System.IO.Path.Combine(root, name)) && new DirectoryInfo(root).GetDirectories(name) is [var d]) return Project(d.FullName);
        }
        return null;
    }

    static Identity Exe(string exe)
    {
        string name = System.IO.Path.GetFileNameWithoutExtension(exe);
        try
        {
            var d = FileVersionInfo.GetVersionInfo(exe).FileDescription?.Trim();
            if (!string.IsNullOrEmpty(d)) name = d;
        }
        catch { }
        if (System.IO.Path.GetFileName(exe).Equals("ollama.exe", StringComparison.OrdinalIgnoreCase)) name = "Ollama command line";
        // a new version folder after an update is still the same app
        return new("exe:" + HashFolder().Replace(VersionFolder().Replace(exe, @"\*"), @"\*").ToLowerInvariant(), name, exe);
    }
}
