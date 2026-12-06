using System.Diagnostics;
using LlvmNet.Runtime;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace LlvmNet;

internal static class Toolchain
{
    internal static string Root
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable("LLVMNET_ROOT");
            if (!string.IsNullOrEmpty(configured)) return Path.GetFullPath(configured);
            for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
                if (Directory.Exists(Path.Combine(directory.FullName, "sysroot")) || File.Exists(Path.Combine(directory.FullName, "llvmnet.slnx")))
                    return directory.FullName;
            return AppContext.BaseDirectory;
        }
    }

    internal static string Executable(string name, string? variable = null)
    {
        string? configured = variable is null ? null : Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrEmpty(configured)) return configured;
        string bundled = Path.Combine(Root, "libexec", "llvm", "bin", name);
        if (File.Exists(bundled)) return bundled;
        // A package precompiled for Windows has the tools as NativeAOT executables, named with .exe.
        return OperatingSystem.IsWindows() && File.Exists(bundled + ".exe") ? bundled + ".exe" : name;
    }

    internal static string[] ExpandResponseFiles(string[] arguments, string? directory = null, HashSet<string>? active = null)
    {
        directory ??= Environment.CurrentDirectory;
        active ??= new(StringComparer.Ordinal);
        List<string> expanded = [];
        foreach (string argument in arguments)
        {
            // As Clang and GCC do, an @ argument that names no file stays as it is: -o @out.o, or a bare @ (review 4.13).
            if (!argument.StartsWith('@') || argument.Length == 1 || !File.Exists(Path.GetFullPath(argument[1..], directory)))
            {
                expanded.Add(argument);
                continue;
            }
            string path = Path.GetFullPath(argument[1..], directory);
            if (!active.Add(path)) throw new ArgumentException($"Recursive response file: {path}");
            if (active.Count > 32) throw new ArgumentException("Response file nesting exceeds 32 levels.");
            expanded.AddRange(ExpandResponseFiles(Tokenize(File.ReadAllText(path)), directory, active));
            active.Remove(path);
        }
        return expanded.ToArray();
    }

    internal static string[] Tokenize(string text)
    {
        List<string> result = [];
        var token = new StringBuilder();
        char quote = '\0';
        bool started = false;
        for (int index = 0; index < text.Length; index++)
        {
            char character = text[index];
            if (character == '\\' && index + 1 < text.Length)
            {
                token.Append(text[++index]);
                started = true;
            }
            else if (quote != '\0')
            {
                if (character == quote) quote = '\0';
                else token.Append(character);
            }
            else if (character is '\'' or '"') { quote = character; started = true; }
            else if (char.IsWhiteSpace(character))
            {
                if (started) { result.Add(token.ToString()); token.Clear(); started = false; }
            }
            else { token.Append(character); started = true; }
        }
        if (quote != '\0') throw new ArgumentException("Unclosed quote in response file.");
        if (started) result.Add(token.ToString());
        return result.ToArray();
    }

    /// <summary>
    /// Writes the launcher for <paramref name="assembly"/>, a POSIX shell script that runs it with dotnet, and on Windows
    /// also <paramref name="output"/>.cmd (or with <paramref name="windows"/>, for a package), which cmd.exe and PowerShell
    /// run by the name without the extension. The script
    /// follows symbolic links to itself, as the kernel does for /proc/self/exe, so a link in another directory finds the
    /// payload, and passes its $0 (LLVMNET_ARGV0) and its resolved path (LLVMNET_EXE) to the runtime, which reports them as
    /// argv[0] and /proc/self/exe (ProcessRuntime.ProgramName and Executable). It runs no utility unless it was reached
    /// through a link, which takes one readlink per link. Both name the payload on their second line
    /// (<see cref="Launchers.Marker"/>), so the host layer and the compiler can start it without a shell. A payload that is
    /// not an image (.dll) is a native executable, which the launchers run themselves (<see cref="Launchers.Start"/>).
    /// </summary>
    internal static void Launcher(string output, string assembly, bool windows = false)
    {
        string relative = Path.GetRelativePath(Path.GetDirectoryName(output)!, assembly);
        // A payload on another drive than the launcher (on Windows, through --write-launcher) has no relative path: the
        // launchers name its full path (review 1.37, TC-26).
        bool rooted = Path.IsPathRooted(relative);
        relative = relative.Replace('\\', '/');
        if (relative.Contains('\n') || relative.Contains('\r')) throw new ArgumentException("Newlines are not supported in executable output paths.");
        string quoted = (rooted ? "" : "\"$root\"/") + "'" + relative.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
        bool image = assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        File.WriteAllText(output, $$"""
            #!/bin/sh
            # {{Launchers.Marker}}{{relative}}
            self=$0
            while [ -h "$self" ]; do
                link=$(readlink -- "$self") || exit 1
                case $link in /*) self=$link ;; *) case $self in */*) self=${self%/*}/$link ;; *) self=$link ;; esac ;; esac
            done
            case $self in */*) directory=${self%/*} ;; *) directory=. ;; esac
            root=$(CDPATH= cd -P -- "${directory:-/}" && pwd -P) || exit 1
            export LLVMNET_ARGV0="$0" LLVMNET_EXE="${root%/}/${self##*/}"
            exec {{(image ? "\"${LLVMNET_DOTNET:-dotnet}\" " : "")}}{{quoted}} "$@"

            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(output, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        if (!windows && !OperatingSystem.IsWindows()) return;
        // %~dpn0 is the launcher's path without .cmd, the script's path beside it: the name Clang and llvm-ar read their mode
        // from, as from a native program's file name.
        string payload = (rooted ? "" : "%~dp0") + relative.Replace('/', '\\').Replace("%", "%%", StringComparison.Ordinal);
        // CRLF line endings: cmd.exe misreads labels in batch files with LF alone. The status is passed on explicitly:
        // "cmd /c launcher.cmd" reports 0 after a bare "exit /b".
        string[] run = image
            ? ["if defined LLVMNET_DOTNET goto configured", $"dotnet \"{payload}\" %*", "exit /b %ERRORLEVEL%", ":configured", $"\"%LLVMNET_DOTNET%\" \"{payload}\" %*"]
            : [$"\"{payload}\" %*"];
        File.WriteAllText(output + ".cmd", string.Join("\r\n", [
            "@echo off",
            $"rem {Launchers.Marker}{relative}",
            "setlocal",
            "set \"LLVMNET_ARGV0=%~dpn0\"",
            "set \"LLVMNET_EXE=%~dpn0\"",
            .. run,
            "exit /b %ERRORLEVEL%",
            ""]));
    }

    /// <summary>
    /// Writes the NativeAOT project for an image into <paramref name="projectDirectory"/>: NativeHost.csproj, a stub
    /// source, and copies of the image, its managed references and system-mode bridge archives, referenced relative to
    /// the project. The directory is relocatable: "dotnet publish NativeHost.csproj -c Release -r &lt;rid&gt;" builds it
    /// on any host with the .NET 10 SDK and that host's native toolchain, which is how portable images are published
    /// for Windows and macOS from a Linux build (docs/user/deployment.md). Returns the assembly name, which names the executable.
    /// </summary>
    internal static string AotProject(string assembly, string projectDirectory, string preference, string instructionSet, bool debug, IReadOnlyList<string> systemLibraries,
        IReadOnlyList<KernelPackage>? kernels = null)
    {
        Directory.CreateDirectory(projectDirectory);
        string projectPath = Path.Combine(projectDirectory, "NativeHost.csproj");
        string assemblyName = AssemblyName.GetAssemblyName(assembly).Name!;
        string sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(assembly))!;
        string image = Path.GetFileName(assembly);
        Copy(assembly);
        var references = new XElement("ItemGroup");
        foreach (string dependency in Directory.EnumerateFiles(sourceDirectory, "*.dll"))
        {
            if (Path.GetFullPath(dependency) == Path.GetFullPath(assembly)) continue;
            Copy(dependency);
            references.Add(new XElement("Reference", new XAttribute("Include", MSBuildEscape(Path.GetFileNameWithoutExtension(dependency))),
                new XElement("HintPath", "$(MSBuildThisFileDirectory)" + MSBuildEscape(Path.GetFileName(dependency)))));
        }
        foreach (string archive in Directory.EnumerateFiles(sourceDirectory, "*.llvmnet-host.a"))
        {
            Copy(archive);
            references.Add(new XElement("NativeLibrary", new XAttribute("Include", "$(MSBuildThisFileDirectory)" + MSBuildEscape(Path.GetFileName(archive)))));
            references.Add(new XElement("DirectPInvoke", new XAttribute("Include", MSBuildEscape(Path.GetFileNameWithoutExtension(archive) + ".so"))));
        }
        // Native kernel packages (SV-13): each identifier's static library, linked when the project is published for it,
        // and its P/Invoke stubs bound directly to it.
        foreach (KernelPackage package in kernels ?? [])
            foreach ((string identifier, (_, string? archive)) in package.Runtimes)
            {
                if (archive is null) continue;
                string copied = Path.Combine("kernels", package.Name, identifier, Path.GetFileName(archive));
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(projectDirectory, copied))!);
                File.Copy(archive, Path.Combine(projectDirectory, copied), true);
                string condition = $"'$(RuntimeIdentifier)' == '{identifier}'";
                references.Add(new XElement("NativeLibrary", new XAttribute("Include", "$(MSBuildThisFileDirectory)" + MSBuildEscape(copied.Replace('\\', '/'))), new XAttribute("Condition", condition)));
                references.Add(new XElement("DirectPInvoke", new XAttribute("Include", package.Library), new XAttribute("Condition", condition)));
            }
        foreach (string library in systemLibraries)
            references.Add(Path.IsPathRooted(library)
                ? new XElement("NativeLibrary", new XAttribute("Include", MSBuildEscape(library)))
                : new XElement("LinkerArg", new XAttribute("Include", MSBuildEscape("-l:" + library))));
        var project = new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup",
                new XElement("TargetFramework", "net10.0"), new XElement("OutputType", "Exe"),
                new XElement("AssemblyName", MSBuildEscape(assemblyName)), new XElement("PublishAot", "true"),
                new XElement("AllowUnsafeBlocks", "true"), new XElement("StripSymbols", debug ? "false" : "true"),
                new XElement("DebugType", debug ? "portable" : "none"),
                new XElement("IlcGenerateMapFile", debug ? "true" : "false"),
                new XElement("IlcOptimizationPreference", preference),
                // No ICU on Linux and macOS, where the host needs none; Windows needs it to resolve IANA time-zone
                // names (TZ=Europe/London) to its own zones, so a win-* executable keeps it (PF-10).
                new XElement("InvariantGlobalization", new XAttribute("Condition", "!$(RuntimeIdentifier.StartsWith('win'))"), "true"),
                // x86-64-v2 and -v3 are x64 levels; a relocatable project published for another architecture keeps its default.
                instructionSet is "x86-64-v2" or "x86-64-v3"
                    ? new XElement("IlcInstructionSet", new XAttribute("Condition", "$(RuntimeIdentifier.EndsWith('-x64'))"), instructionSet)
                    : new XElement("IlcInstructionSet", instructionSet == "native" ? "native" : ""),
                new XElement("EnableDefaultCompileItems", "false"),
                // Cross-publishing from Linux x64 to linux-arm64 (XP-05) links with clang and the aarch64 cross sysroot
                // (Debian's libc6-dev-arm64-cross and libgcc-*-dev-arm64-cross) and strips with the cross objcopy.
                new XElement("ObjCopyName", new XAttribute("Condition", "'$(RuntimeIdentifier)' == 'linux-arm64' and '$(NETCoreSdkRuntimeIdentifier)' == 'linux-x64'"), "aarch64-linux-gnu-objcopy")),
            new XElement("ItemGroup", new XElement("Compile", new XAttribute("Include", "NativeHost.cs"))), references,
            new XElement("Target", new XAttribute("Name", "UseEmittedCil"), new XAttribute("AfterTargets", "CoreCompile"),
                new XElement("Copy", new XAttribute("SourceFiles", "$(MSBuildThisFileDirectory)" + MSBuildEscape(image)), new XAttribute("DestinationFiles", "@(IntermediateAssembly)")))));
        project.Save(projectPath);
        File.WriteAllText(Path.Combine(projectDirectory, "NativeHost.cs"), "internal static class NativeHost\n{\n    private static int Main(string[] args) => 0;\n}\n");
        // The project must build the same wherever it is placed: stop MSBuild from importing a Directory.Build.props or
        // .targets of an enclosing tree (a repository's TreatWarningsAsErrors would turn the trim warnings into errors).
        foreach (string name in new[] { "Directory.Build.props", "Directory.Build.targets" })
            File.WriteAllText(Path.Combine(projectDirectory, name), "<Project />\n");
        // An offline feed (scripts/nativeaot-feed.sh) replaces every configured NuGet source for the restore.
        if (NuGetFeed is string feed)
            new XDocument(new XElement("configuration", new XElement("packageSources", new XElement("clear"),
                new XElement("add", new XAttribute("key", "llvmnet"), new XAttribute("value", feed))))).Save(Path.Combine(projectDirectory, "nuget.config"));
        return assemblyName;

        void Copy(string file)
        {
            string destination = Path.Combine(projectDirectory, Path.GetFileName(file));
            if (Path.GetFullPath(file) != Path.GetFullPath(destination)) File.Copy(file, destination, true);
        }
    }

    /// <summary>
    /// A name as MSBuild reads it literally (review 2.2, TC-26): the project's values are XML-escaped by XElement, but MSBuild
    /// also expands $(...), @(...) and %(...), splits items at ';' and globs '*' and '?', so a file or library name that
    /// holds them is written with MSBuild's %XX escapes, which it undoes where it uses the value.
    /// </summary>
    internal static string MSBuildEscape(string value)
    {
        var escaped = new StringBuilder(value.Length);
        foreach (char character in value)
            if (character is '%' or '$' or '@' or '\'' or ';' or '?' or '*' or '(' or ')') escaped.Append('%').Append(((int)character).ToString("X2"));
            else escaped.Append(character);
        return escaped.ToString();
    }

    /// <summary>LLVMNET_NUGET_FEED: a folder feed or URL that the NativeAOT project restores from instead of the configured sources.</summary>
    internal static string? NuGetFeed => Environment.GetEnvironmentVariable("LLVMNET_NUGET_FEED") is { Length: > 0 } feed ? feed : null;

    private static string Dotnet => Environment.GetEnvironmentVariable("LLVMNET_DOTNET") is { Length: > 0 } dotnet ? dotnet : "dotnet";

    /// <summary>
    /// Checks what "dotnet publish" with PublishAot needs before it runs, so a missing prerequisite is one line naming
    /// the fix instead of the SDK's own error from deep inside the publish (TC-12): the .NET 10 SDK, the ILCompiler
    /// package in an offline feed, and the target's native toolchain (docs/user/deployment.md).
    /// </summary>
    internal static void CheckNativeAotPrerequisites(string rid, bool verbose)
    {
        string host = RuntimeInformation.RuntimeIdentifier;
        if (!(OperatingSystem.IsLinux() && rid.StartsWith("linux-", StringComparison.Ordinal) || rid == host))
            throw new InvalidOperationException($"NativeAOT prerequisite missing: {rid} executables cannot be published from {host}. Write the project with --aot-project <dir> and run \"dotnet publish NativeHost.csproj -c Release -r {rid}\" on a {(rid.StartsWith("win-", StringComparison.Ordinal) ? "Windows" : rid.StartsWith("osx-", StringComparison.Ordinal) ? "macOS" : rid)} host.");
        CheckSdk("NativeAOT", verbose);
        if (NuGetFeed is string feed && Directory.Exists(feed))
        {
            foreach (string package in new[] { "microsoft.dotnet.ilcompiler", $"runtime.{rid}.microsoft.dotnet.ilcompiler", $"microsoft.netcore.app.runtime.{rid}" })
                if (!Directory.EnumerateFiles(feed, package + ".*.nupkg").Any())
                    throw new InvalidOperationException($"NativeAOT prerequisite missing: the offline feed {feed} has no {package} package; fill it with \"scripts/nativeaot-feed.sh {feed} {rid}\" on a host with access to NuGet.");
        }
        if (!OperatingSystem.IsLinux()) return;
        bool cross = rid != host;
        if (cross && rid != "linux-arm64") throw new InvalidOperationException($"NativeAOT prerequisite missing: cross-publishing to {rid} from {host} is not supported; linux-arm64 is the only cross target (docs/user/deployment.md).");
        // A cross build links with --target=, which gcc does not accept: the SDK's gcc fallback cannot cross-link (review
        // 1.35, TC-26).
        string? configured = Environment.GetEnvironmentVariable("CppCompilerAndLinker") is { Length: > 0 } name ? name : null;
        string? compiler = configured ?? (cross ? new[] { "clang" } : ["clang", "gcc"]).FirstOrDefault(OnPath);
        if (compiler is null && cross)
            throw new InvalidOperationException($"NativeAOT prerequisite missing: clang, which links {rid} executables on this host (the SDK passes it --target=aarch64-linux-gnu, which gcc does not accept). Install clang (Debian and Ubuntu: apt-get install clang zlib1g-dev), or name it with CppCompilerAndLinker.");
        if (compiler is null)
            throw new InvalidOperationException($"NativeAOT prerequisite missing: a C compiler and linker for {rid}. Install clang (Debian and Ubuntu: apt-get install clang zlib1g-dev); the SDK runs 'clang' or 'gcc' from PATH, or the one named by CppCompilerAndLinker.");
        List<string> probe = ["-x", "c", "-", "-o", "/dev/null", "-lz"];
        if (cross)
        {
            probe.InsertRange(0, ["--target=aarch64-linux-gnu"]);
            if (!OnPath("aarch64-linux-gnu-objcopy"))
                throw new InvalidOperationException("NativeAOT prerequisite missing: aarch64-linux-gnu-objcopy, which strips the cross-published executable (Debian: apt-get install binutils-aarch64-linux-gnu).");
        }
        string linkerOutput;
        int linkerStatus;
        try { linkerOutput = Capture(compiler, probe, verbose, "int main(void) { return 0; }\n", out linkerStatus); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            throw new InvalidOperationException($"NativeAOT prerequisite missing: a C compiler and linker for {rid}. '{compiler}'{(configured is null ? "" : ", which CppCompilerAndLinker names,")} cannot be run ({error.Message}).");
        }
        if (linkerStatus != 0)
        {
            string hint = linkerOutput.Contains("-lz", StringComparison.Ordinal) ? "zlib's development files are missing (Debian: apt-get install zlib1g-dev)"
                : cross && linkerOutput.Contains("--target", StringComparison.Ordinal) ? $"'{compiler}' does not accept --target=aarch64-linux-gnu, which the SDK passes it for a cross build; name clang with CppCompilerAndLinker"
                : cross ? "the aarch64 cross sysroot is missing (Debian: apt-get install libc6-dev-arm64-cross libgcc-<version>-dev-arm64-cross)" : $"'{compiler}' cannot link a program";
            throw new InvalidOperationException($"NativeAOT prerequisite missing: {hint}. The linker probe said: {linkerOutput.Trim().Split('\n').LastOrDefault(line => line.Contains("error", StringComparison.OrdinalIgnoreCase)) ?? linkerOutput.Trim()}");
        }
    }

    private static bool OnPath(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Any(directory => directory.Length > 0 && File.Exists(Path.Combine(directory, name)));

    private static string Capture(string executable, IEnumerable<string> arguments, bool verbose) => Capture(executable, arguments, verbose, null, out int status) is string text && status == 0 ? text
        : throw new InvalidOperationException($"'{executable} {string.Join(" ", arguments)}' failed");

    internal static string Capture(string executable, IEnumerable<string> arguments, bool verbose, string? input, out int status)
    {
        ProcessStartInfo start = Start(executable, arguments);
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.RedirectStandardInput = input is not null;
        if (verbose) Console.Error.WriteLine(executable + " " + string.Join(" ", start.ArgumentList.Select(argument => System.Text.Json.JsonSerializer.Serialize(argument))));
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"Cannot start {executable}");
        // Both pipes are read at once: a tool that fills one while the other is read to its end would wait forever.
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        if (input is not null) { process.StandardInput.Write(input); process.StandardInput.Close(); }
        process.WaitForExit();
        status = process.ExitCode;
        return output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult();
    }

    internal static int NativeAot(string assembly, string output, string temporary, string? rid, string preference, string instructionSet, bool verbose, bool debug, IReadOnlyList<string> systemLibraries,
        IReadOnlyList<KernelPackage>? kernels = null)
    {
        if (instructionSet == "native" && rid is not null && rid != RuntimeInformation.RuntimeIdentifier)
            throw new ArgumentException("Host CPU instruction selection requires the current host runtime identifier.");
        if (instructionSet is "x86-64-v2" or "x86-64-v3" && !(rid ?? RuntimeInformation.RuntimeIdentifier).EndsWith("-x64", StringComparison.Ordinal))
            throw new ArgumentException($"--aot-instruction-set {instructionSet} is an x64 instruction set; the target is {rid ?? RuntimeInformation.RuntimeIdentifier}.");
        CheckNativeAotPrerequisites(rid ?? RuntimeInformation.RuntimeIdentifier, verbose);
        string projectDirectory = Path.Combine(temporary, "aot");
        string projectPath = Path.Combine(projectDirectory, "NativeHost.csproj");
        string assemblyName = AotProject(assembly, projectDirectory, preference, instructionSet, debug, systemLibraries, kernels);
        string publish = Path.Combine(projectDirectory, "publish");
        List<string> arguments = ["publish", projectPath, "-c", "Release", "-r", rid ?? RuntimeInformation.RuntimeIdentifier, "-o", publish, "--nologo", "-v", verbose ? "normal" : "minimal"];
        int result = Run(Dotnet, arguments, verbose);
        if (result != 0) return result;
        string native = Path.Combine(publish, assemblyName + ((rid ?? RuntimeInformation.RuntimeIdentifier).StartsWith("win-", StringComparison.Ordinal) ? ".exe" : ""));
        if (!File.Exists(native)) throw new FileNotFoundException("NativeAOT did not produce the requested executable.", native);
        // As for a JIT image, -o may name a directory that does not exist yet.
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.Copy(native, output, true);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(output, File.GetUnixFileMode(native));
        return 0;
    }

    /// <summary>The runtime identifiers --readytorun compiles for.</summary>
    internal static readonly string[] ReadyToRunTargets = ["linux-x64", "linux-arm64", "win-x64", "win-arm64", "osx-x64", "osx-arm64"];

    /// <summary>
    /// --readytorun &lt;rid&gt; (JP-06, ADR-17): precompiles a JIT image for one runtime identifier. crossgen2 compiles the
    /// image and LlvmNet.Runtime.dll into one composite image (&lt;name&gt;.r2r.dll beside them), each assembly its own
    /// version bubble: with --inputbubble the composite recorded the framework's own build, and an image compiled against
    /// the 10.0.13 runtime pack stopped at start on 10.0.14 (MVID mismatch), while one bubble per assembly ran no slower
    /// (dhrystone, memcpy, float80). The JIT then starts from optimized code,
    /// which it still tiers up, and keeps it for a method its tier-1 recompilation would give minimal optimization. A
    /// restore of a generated project with PublishReadyToRun brings crossgen2 for this host and the target's runtime
    /// pack, from NuGet or the offline feed (LLVMNET_NUGET_FEED, scripts/nativeaot-feed.sh), as NativeAOT's project
    /// does. The image then loads only on that identifier's hosts.
    /// </summary>
    internal static int ReadyToRun(string assembly, string rid, string temporary, bool verbose)
    {
        if (!ReadyToRunTargets.Contains(rid))
            throw new ArgumentException($"--readytorun requires one of {string.Join(", ", ReadyToRunTargets)}; {rid} is not one.");
        CheckSdk("ReadyToRun", verbose);
        if (NuGetFeed is string feed && Directory.Exists(feed))
            foreach (string package in new[] { $"microsoft.netcore.app.crossgen2.{RuntimeInformation.RuntimeIdentifier}", $"microsoft.netcore.app.runtime.{rid}" })
                if (!Directory.EnumerateFiles(feed, package + ".*.nupkg").Any())
                    throw new InvalidOperationException($"ReadyToRun prerequisite missing: the offline feed {feed} has no {package} package; fill it with \"scripts/nativeaot-feed.sh {feed} {rid}\" on a host with access to NuGet.");
        string project = Path.Combine(temporary, "readytorun");
        Directory.CreateDirectory(project);
        new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFramework", "net10.0"), new XElement("OutputType", "Exe"),
                new XElement("RuntimeIdentifier", rid), new XElement("SelfContained", "false"), new XElement("PublishReadyToRun", "true"))))
            .Save(Path.Combine(project, "ReadyToRun.csproj"));
        foreach (string stub in new[] { "Directory.Build.props", "Directory.Build.targets" })
            File.WriteAllText(Path.Combine(project, stub), "<Project />\n");
        if (NuGetFeed is string source)
            new XDocument(new XElement("configuration", new XElement("packageSources", new XElement("clear"),
                new XElement("add", new XAttribute("key", "llvmnet"), new XAttribute("value", source))))).Save(Path.Combine(project, "nuget.config"));
        int restored = Run(Dotnet, ["restore", Path.Combine(project, "ReadyToRun.csproj"), "--nologo", "-v", verbose ? "normal" : "quiet"], verbose);
        if (restored != 0 || DryRun) return restored;
        // The restore records the packs it downloaded and the packages folders it found them in.
        using var assets = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(project, "obj", "project.assets.json")));
        string Pack(string id) => RestoredPack(assets.RootElement, id) ?? throw new InvalidOperationException($"ReadyToRun prerequisite missing: the restore did not provide {id}.");
        string crossgen = Path.Combine(Pack($"Microsoft.NETCore.App.Crossgen2.{RuntimeInformation.RuntimeIdentifier}"), "tools", OperatingSystem.IsWindows() ? "crossgen2.exe" : "crossgen2");
        string framework = Path.Combine(Pack($"Microsoft.NETCore.App.Runtime.{rid}"), "runtimes", rid, "lib", "net10.0");
        string directory = Path.GetDirectoryName(Path.GetFullPath(assembly))!;
        string name = Path.GetFileNameWithoutExtension(assembly);
        string runtime = Path.Combine(directory, "LlvmNet.Runtime.dll");
        string compiled = Path.Combine(temporary, "readytorun-out");
        Directory.CreateDirectory(compiled);
        List<string> arguments = [assembly, runtime, "--composite", "-r", Path.Combine(framework, "*.dll")];
        // Extensions and --cil-reference assemblies beside the image stay IL, outside the bubble.
        foreach (string reference in Directory.EnumerateFiles(directory, "*.dll"))
            if (Path.GetFullPath(reference) != Path.GetFullPath(assembly) && Path.GetFullPath(reference) != Path.GetFullPath(runtime) && !reference.EndsWith(".r2r.dll", StringComparison.OrdinalIgnoreCase))
                arguments.AddRange(["-r", reference]);
        arguments.AddRange([$"--targetos:{rid.Split('-')[0].Replace("win", "windows")}", $"--targetarch:{rid.Split('-')[1]}", "-O", "-o", Path.Combine(compiled, name + ".r2r.dll")]);
        // crossgen2 names every file it writes; that is shown with -v, or with the error when it fails.
        string log = Capture(crossgen, arguments, verbose, null, out int result);
        if (result != 0 || verbose) Console.Error.Write(log);
        if (result != 0) return result;
        foreach (string file in Directory.EnumerateFiles(compiled))
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)), true);
        return 0;
    }

    /// <summary>
    /// The directory of a pack a restore downloaded (a downloadDependencies entry of project.assets.json): in the global
    /// packages folder or in a fallback folder that already had it, which the restore lists after it (review 1.34, TC-26).
    /// </summary>
    internal static string? RestoredPack(System.Text.Json.JsonElement assets, string id)
    {
        foreach (var framework in assets.GetProperty("project").GetProperty("frameworks").EnumerateObject())
            if (framework.Value.TryGetProperty("downloadDependencies", out var downloads))
                foreach (var download in downloads.EnumerateArray())
                    if (string.Equals(download.GetProperty("name").GetString(), id, StringComparison.OrdinalIgnoreCase))
                    {
                        string version = download.GetProperty("version").GetString()!.Trim('[', ']').Split(',')[0].Trim();
                        foreach (var folder in assets.GetProperty("packageFolders").EnumerateObject())
                            if (Path.Combine(folder.Name, id.ToLowerInvariant(), version) is var pack && Directory.Exists(pack))
                                return pack;
                    }
        return null;
    }

    /// <summary>The .NET 10 SDK, which NativeAOT and ReadyToRun builds restore their packages with.</summary>
    private static void CheckSdk(string purpose, bool verbose)
    {
        string sdks;
        try
        {
            sdks = Capture(Dotnet, ["--list-sdks"], verbose);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException($"{purpose} prerequisite missing: the .NET 10 SDK. '{Dotnet}' cannot be run ({error.Message}); install the SDK (https://dotnet.microsoft.com/download/dotnet/10.0) or set LLVMNET_DOTNET to it.");
        }
        if (!sdks.Split('\n').Any(line => line.StartsWith("10.", StringComparison.Ordinal)))
            throw new InvalidOperationException($"{purpose} prerequisite missing: the .NET 10 SDK. '{Dotnet} --list-sdks' reports {(sdks.Trim().Length == 0 ? "no SDK (only a runtime is installed)" : sdks.Trim().Replace('\n', ';'))}; install the .NET 10 SDK, not just the runtime.");
    }

    /// <summary>With -###, every command is printed instead of run.</summary>
    internal static bool DryRun { get; set; }

    internal static int Run(string executable, IEnumerable<string> arguments, bool verbose = false, bool isolatedHeaders = false)
    {
        ProcessStartInfo start = Start(executable, arguments);
        if (isolatedHeaders)
            foreach (string name in new[] { "CPATH", "C_INCLUDE_PATH", "CPLUS_INCLUDE_PATH", "OBJC_INCLUDE_PATH", "SDKROOT" })
                start.Environment.Remove(name);
        if (verbose || DryRun) Console.Error.WriteLine(executable + " " + string.Join(" ", start.ArgumentList.Skip(start.FileName == executable ? 0 : 1).Select(argument => System.Text.Json.JsonSerializer.Serialize(argument))));
        if (DryRun) return 0;
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"Cannot start {executable}");
        process.WaitForExit();
        return process.ExitCode;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> payloads = new(StringComparer.Ordinal);

    /// <summary>
    /// How to start a tool. An llvmnet launcher, as the LLVM tools of a portable toolchain are (llvmnet-built clang, flang,
    /// opt, llvm-ar), starts its payload with dotnet directly (<see cref="Launchers"/>), under its own name as argv[0].
    /// Anything else starts directly. On Windows the arguments of a portable program name paths in the program's form
    /// (<see cref="ProgramArgument"/>): a launcher's payload, and the toolchain's own tools in libexec/llvm/bin, which a
    /// package precompiled for Windows has as NativeAOT executables (XP-14) and which are llvmnet-built on every Windows host.
    /// </summary>
    internal static ProcessStartInfo Start(string executable, IEnumerable<string> arguments)
    {
        string? payload = payloads.GetOrAdd(executable, Launchers.Payload);
        ProcessStartInfo start = payload is null ? new ProcessStartInfo(executable) { UseShellExecute = false } : Launchers.Start(executable, payload, executable);
        bool programPaths = OperatingSystem.IsWindows() && (payload is not null || InDirectory(executable, Path.Combine(Root, "libexec", "llvm", "bin")));
        foreach (string argument in programPaths ? ProgramArguments(arguments, LlvmManaged.ProgramPath) : arguments)
            start.ArgumentList.Add(argument);
        return start;
    }

    /// <summary>Whether an executable named by a path is in <paramref name="directory"/>; a bare name (dotnet, clang-22) is
    /// looked up on PATH, not in the current directory, so it never is.</summary>
    internal static bool InDirectory(string executable, string directory) => executable.IndexOfAny(['/', '\\']) >= 0 &&
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(executable)), Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase);

    /// <summary>Options whose value, joined to them, is a path: on Windows it is given to a portable tool in the program's form.</summary>
    private static readonly string[] PathOptions = [.. new[] { "-I", "-L", "-o", "-F", "-J", "@", "-isystem", "-iquote", "-idirafter", "-include", "-imacros",
        "-isysroot", "-iprefix", "-iwithprefix", "-include-pch", "-MF", "-MT", "-MQ", "-module-dir", "--sysroot=", "-resource-dir=", "-fmodule-file=",
        "-fdebug-compilation-dir=", "-fcoverage-compilation-dir=", "-object-file-name=",
        "-fprofile-instr-generate=", "-fprofile-instr-use=", "-fprofile-use=", "-fprofile-generate=", "-fcrash-diagnostics-dir=",
        "--internalize-public-api-file=" }.OrderByDescending(option => option.Length)];

    /// <summary>Options whose value, joined to them, is <c>OLD=NEW</c>, two paths split at the first '=' as Clang splits them.</summary>
    private static readonly string[] PrefixMapOptions = ["-fdebug-prefix-map=", "-ffile-prefix-map=", "-fmacro-prefix-map=", "-fcoverage-prefix-map="];

    /// <summary>Options whose separate value is not a path: a macro, a language, a target or a name.</summary>
    private static readonly HashSet<string> NamedValueOptions = new(StringComparer.Ordinal) { "-D", "-U", "-x", "-arch", "-target", "-mthread-model",
        "-meabi", "-G", "-hlsl-entry", "--analyzer-output", "-darwin-target-variant", "-darwin-target-variant-triple", "-fexperimental-openacc-macro-override" };

    /// <summary>
    /// The arguments for a portable tool on Windows, where the program sees paths in its own form (docs/dev/host-abi.md):
    /// "C:\src\a.c" is "/c/src/a.c", and a relative "src\a.c" is "src/a.c", which LLVM's POSIX path functions split as the
    /// directory of a quoted #include. <paramref name="path"/> converts one path. That applies to an argument that is not an
    /// option, unless it is the separate value of an option that names something else (-D NAME=C:\x, -x c); to the value
    /// joined to a path option (-IC:\include, --sysroot=C:\root); and to both sides of a prefix map
    /// (-ffile-prefix-map=C:\src=D:\out). Other options (-DNAME=C:\x) pass unchanged.
    /// </summary>
    internal static IEnumerable<string> ProgramArguments(IEnumerable<string> arguments, Func<string, string> path)
    {
        bool named = false;
        foreach (string argument in arguments)
        {
            if (named) { named = false; yield return argument; continue; }
            named = NamedValueOptions.Contains(argument);
            yield return ProgramArgument(argument, path);
        }
    }

    private static string ProgramArgument(string argument, Func<string, string> path)
    {
        if (argument.Length == 0) return argument;
        if (argument[0] != '-' && argument[0] != '@') return path(argument);
        foreach (string option in PrefixMapOptions)
            if (argument.StartsWith(option, StringComparison.Ordinal) && argument.IndexOf('=', option.Length) is int separator and > 0)
                return option + path(argument[option.Length..separator]) + "=" + path(argument[(separator + 1)..]);
        foreach (string option in PathOptions)
            if (argument.Length > option.Length && argument.StartsWith(option, StringComparison.Ordinal))
                return option + path(argument[option.Length..]);
        return argument;
    }
}
