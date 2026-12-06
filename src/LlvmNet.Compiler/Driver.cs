using LlvmNet.Runtime;

namespace LlvmNet;

internal sealed class CompilerOptions
{
    internal bool Library { get; set; }
    /// <summary>--embed-libc: a portable library that links and initializes the C library itself (XP-04).</summary>
    internal bool EmbedLibc { get; set; }
    /// <summary>With --embed-libc, the names the library exports: the inputs' default-visibility definitions.</summary>
    internal HashSet<string>? EmbeddedExports { get; set; }
    internal string Runtime { get; set; } = "portable";
    internal bool Verbose { get; set; }
    internal bool NativeAot { get; set; }
    /// <summary>--readytorun: the runtime identifier the JIT image is precompiled for (JP-06), or null for an IL-only image.</summary>
    internal string? ReadyToRun { get; set; }
    /// <summary>The instruction set the frontend may assume (--isa, ADR-16): baseline, x86-64-v2, x86-64-v3 or wasm-simd128.</summary>
    internal string Isa { get; set; } = "baseline";
    internal bool Simd128 => Isa == "wasm-simd128";
    /// <summary>
    /// The hidden --vector-lowering choice, for comparisons and tests: auto (the default) lowers vector code to Vector128
    /// except in the functions VectorEmitter.Legalize scalarizes, typed scalarizes only what the lowering cannot
    /// translate, and scalar scalarizes every vector, as llvmnet did before the typed lowering.
    /// </summary>
    internal string VectorLowering { get; set; } = "auto";
    /// <summary>Whether vector IR is lowered to Vector128 (ADR-16 Level 1).</summary>
    internal bool TypedVectors => VectorLowering != "scalar";
    /// <summary>The hidden --vector-idioms choice: on (the default) runs the sums of absolute differences and of 16-bit
    /// products as psadbw and pmaddwd (VectorEmitter.Idioms), off as their literal dataflow, for comparisons.</summary>
    internal bool VectorIdioms { get; set; } = true;
    /// <summary>The bits of a typed vector fragment, 128 or 256 (--vector-width, SV-06).</summary>
    internal int VectorWidth { get; set; } = 128;
    internal bool TrapMissingArguments { get; set; }
    internal bool DiagnoseLimits { get; set; }
    /// <summary>--report-simd: the vector code's functions, recognized reductions and SIMD helpers by class (SimdReport).</summary>
    internal bool ReportSimd { get; set; }
    internal bool CheckIndirectCalls { get; set; }
    /// <summary>Prints llvmnet's warnings while translating; -w, as for the frontend, silences them.</summary>
    internal Diagnostics? Warnings { get; set; }
    internal string AbiTag => Runtime == "system" ? "system-linux-x64-v1" : PortableAbi.Tag;
    internal List<string> SystemLibraries { get; } = [];
    internal List<string> CilReferences { get; } = [];
    /// <summary>Native extensions an image links (portable mode): referenced, registered at start and listed in its metadata.</summary>
    internal List<ExtensionPackage> Extensions { get; } = [];
    /// <summary>Native extensions a system-mode image links: their Linux libraries, registered by name and listed in its metadata.</summary>
    internal List<ExtensionPackage> SystemExtensions { get; } = [];
    /// <summary>The native kernel packages the image calls (--native-kernels, SV-13).</summary>
    internal List<KernelPackage> KernelPackages { get; } = [];
    /// <summary>System mode: native object files (assembled kernels) linked into the image's native library (SV-15).</summary>
    internal List<NativeObject> NativeObjects { get; } = [];
    /// <summary>--native-not-leaf: the native objects' functions called with .NET's GC transition, because they call back
    /// into the program or block; the others are leaves, called without it (SA-15).</summary>
    internal HashSet<string> NativeNotLeaf { get; } = new(StringComparer.Ordinal);
}

/// <summary>A native object file and its global symbols: the functions and data it defines and the symbols it references.
/// <paramref name="Source"/> is how messages name it: the input, the assembly source or archive(member).</summary>
internal sealed record NativeObject(string Path, IReadOnlySet<string> Functions, IReadOnlySet<string> Data, IReadOnlySet<string> Undefined)
{
    internal string Source { get; init; } = Path;
}

/// <summary>One link input: a source or object with the language in effect for it (from -x), or an archive with its whole-archive state.</summary>
internal sealed record LinkInput(string Path, string? Language, bool WholeArchive);

/// <summary>
/// The interpreted command line: every option classified by the table (<see cref="DriverOptions"/>) for the selected
/// runtime mode, with the handled ones applied, the forwarded ones collected in order and the rejected ones reported.
/// </summary>
internal sealed class Invocation
{
    internal CompilerOptions Options { get; } = new();
    internal string Driver { get; private set; }
    internal List<string> Frontend { get; } = [];
    internal List<LinkInput> Inputs { get; } = [];
    internal List<string> SearchPaths { get; } = [];
    /// <summary>-l libraries with the whole-archive state in effect where each was named, and the number of inputs before
    /// each: a library links where it is on the command line, among the inputs.</summary>
    internal List<(string Name, bool WholeArchive, int Position)> Libraries { get; } = [];
    internal string? Output { get; private set; }
    internal string? KeepIr { get; private set; }
    internal bool CompileOnly { get; private set; }
    internal bool Textual { get; private set; }
    internal bool Preprocess { get; private set; }
    internal bool EmitLlvm { get; private set; }
    internal bool DependencyOnly { get; private set; }
    internal bool SyntaxOnly { get; private set; }
    internal bool Relocatable { get; private set; }
    internal bool DryRun { get; private set; }
    internal bool AotDebug { get; private set; }
    internal bool LinkerVersion { get; private set; }
    internal bool StartFiles { get; private set; } = true;
    internal bool DefaultLibraries { get; private set; } = true;
    internal bool CxxLibraries { get; private set; } = true;
    internal bool ModuleDirectoryGiven { get; private set; }
    internal string? RuntimeId { get; private set; }
    internal string? AotProject { get; private set; }
    internal string? AotInstructionSet { get; private set; }
    internal string AotPreference { get; private set; } = "Balanced";
    /// <summary>--extension names, in order.</summary>
    internal List<string> ExtensionNames { get; } = [];
    /// <summary>The directories of the native kernel packages to resolve undefined functions against (--native-kernels).</summary>
    internal List<string> KernelDirectories { get; } = [];
    /// <summary>Whether the command line gives --vector-width, which then wins over the width x86-64-v3 implies.</summary>
    internal bool VectorWidthGiven { get; private set; }
    /// <summary>The highest level an x86 feature flag names in portable mode, and the flag, applied after the parse.</summary>
    private (string Level, string Flag)? isaAlias;
    /// <summary>Where the notes on options without effect go: with -v only.</summary>
    private readonly Diagnostics? notes;
    /// <summary>The hidden --print-kernel-data: a file of the data names a kernel package shares with the program.</summary>
    internal string? KernelData { get; private set; }
    internal bool ListExtensions { get; private set; }
    /// <summary>The hidden --print-llvm-imports: the C names the compiler calls in its LLVM, the roots of LlvmNet.Llvm.dll (XP-04).</summary>
    internal bool PrintLlvmImports { get; private set; }
    /// <summary>The hidden --write-launcher=&lt;payload&gt;: write -o's launcher for an existing payload, as a POSIX script and a .cmd (scripts/selfhost/build-tools.sh).</summary>
    internal string? WriteLauncher { get; private set; }
    /// <summary>The hidden --write-aot-project=&lt;image&gt;: write the NativeAOT project of an existing image into -o's directory, as --aot-project does for a link (scripts/aot-tools.sh).</summary>
    internal string? WriteAotProject { get; private set; }
    /// <summary>--install-extension: a built extension package to install in the sysroot's ext/ directory.</summary>
    internal string? InstallExtension { get; private set; }
    /// <summary>--uninstall-extension: the name of an installed extension to remove.</summary>
    internal string? UninstallExtension { get; private set; }
    /// <summary>Queries the frontend answers (--version, -dumpmachine, -print-...), run instead of a compilation.</summary>
    internal List<string> Queries { get; } = [];

    internal Invocation(IReadOnlyList<ParsedArgument> arguments, string driver)
    {
        Driver = driver;
        // The mode decides how several options are treated, so it is read before anything is classified.
        foreach (ParsedArgument argument in arguments)
            if (argument.Is("--runtime")) Options.Runtime = argument.Value!;
        if (Options.Runtime == "managed-host")
            throw new ArgumentException("--runtime=managed-host was removed (ADR-04); use --runtime=portable for a platform-neutral .NET ABI or --runtime=system for the native Linux ABI.");
        if (Options.Runtime is not ("system" or "portable")) throw new ArgumentException("--runtime requires portable or system.");
        // With -v, wherever it is, an option without effect gets a note, in the colors the command line asks for (review
        // 1.37 and 2.9, TC-26).
        if (arguments.Any(other => other.Is("-v"))) notes = new Diagnostics([.. arguments.SelectMany(argument => argument.AsGiven)]);
        List<string> linker = [];
        string? language = null;
        bool wholeArchive = false;
        foreach (ParsedArgument argument in arguments)
        {
            if (argument.Spec is null)
            {
                // Linker options between inputs apply to the archives that follow them (--whole-archive).
                wholeArchive = ApplyLinker(linker, wholeArchive);
                linker.Clear();
                Inputs.Add(new LinkInput(argument.Text, language, wholeArchive));
                continue;
            }
            OptionSpec spec = argument.Spec;
            switch (spec.For(Options.Runtime))
            {
                case Handling.Rejected:
                    // Naming the portable target itself changes nothing: build systems pass back what -dumpmachine reported.
                    if (Options.Runtime == "portable" && (argument.Is("--target=") && argument.Text == "--target=" + PortableAbi.Triple ||
                        argument.Is("-target") && argument.Value == PortableAbi.Triple))
                        continue;
                    throw new ArgumentException(DriverOptions.RejectionMessage(spec, argument.Text, Options.Runtime));
                case Handling.Ignored:
                    notes?.Note(null, DriverOptions.IgnoredNote(spec, argument.Text, Options.Runtime));
                    continue;
                case Handling.Forwarded:
                    Frontend.AddRange(argument.AsGiven);
                    if (spec.Name is "-module-dir" or "-J") ModuleDirectoryGiven = true;
                    continue;
            }
            string value = argument.Value ?? "";
            switch (spec.Name)
            {
                case "-c": CompileOnly = true; break;
                case "-S": Textual = true; CompileOnly = true; break;
                case "-E": Preprocess = true; break;
                case "-M" or "-MM": DependencyOnly = true; Frontend.Add(argument.Text); break;
                case "-fsyntax-only": SyntaxOnly = true; Frontend.Add(argument.Text); break;
                case "-emit-llvm" or "--emit-llvm": EmitLlvm = true; break;
                case "-r": Relocatable = true; EmitLlvm = true; break;
                case "-shared" or "--emit-library": Options.Library = true; break;
                case "-o": Output = value; break;
                case "-x": language = value == "none" ? null : value; break;
                case "-###": DryRun = true; break;
                case "-L": SearchPaths.Add(value); break;
                case "-l":
                    wholeArchive = ApplyLinker(linker, wholeArchive);
                    linker.Clear();
                    Libraries.Add((value, wholeArchive, Inputs.Count));
                    break;
                case "-nostdlib": StartFiles = false; DefaultLibraries = false; break;
                case "-nostartfiles": StartFiles = false; break;
                case "-nodefaultlibs": DefaultLibraries = false; break;
                case "-nostdlib++": CxxLibraries = false; break;
                case "-Wl,": linker.AddRange(value.Split(',')); break;
                case "-Xlinker": linker.Add(value); break;
                case "--runtime": break;
                case "--portable-sysroot": PortableAbi.SysrootOverride = Path.GetFullPath(value); break;
                case "--simd128": Options.Isa = "wasm-simd128"; break;
                case "--isa=":
                    // The instruction set the frontend may assume (ADR-16): baseline; x86-64-v2 and x86-64-v3, whose macros
                    // and SSE to AVX2 intrinsics the runtime's helpers translate (Level 2); or wasm-simd128, the SIMD128
                    // header path (--simd128). neon comes with its helpers (SV-11).
                    if (value is "neon")
                        throw new ArgumentException($"--isa={value} is not implemented yet; the supported levels are baseline, x86-64-v2, x86-64-v3 and wasm-simd128.");
                    if (value is not ("baseline" or "x86-64-v2" or "x86-64-v3" or "wasm-simd128")) throw new ArgumentException("--isa requires baseline, x86-64-v2, x86-64-v3 or wasm-simd128.");
                    Options.Isa = value;
                    break;
                case var alias when DriverOptions.IsaAliases.Contains(alias) || DriverOptions.IsaV3Aliases.Contains(alias):
                    // An x86 SIMD feature flag in portable mode (system mode forwards it): its level, unless a higher one is
                    // already given, and the flag itself for Clang, which enables what it names (-mpclmul beyond the level).
                    // The highest level the command line names applies, wherever --isa is (review 1.33, TC-26): see Validate.
                    string level = DriverOptions.IsaV3Aliases.Contains(alias) ? "x86-64-v3" : "x86-64-v2";
                    if (isaAlias is not { Level: "x86-64-v3" }) isaAlias = (level, argument.Text);
                    Frontend.Add(argument.Text);
                    break;
                case "--vector-width=":
                    if (value is not ("128" or "256")) throw new ArgumentException("--vector-width requires 128 or 256.");
                    Options.VectorWidth = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                    VectorWidthGiven = true;
                    break;
                case "--vector-lowering=":
                    if (value is not ("auto" or "typed" or "scalar")) throw new ArgumentException("--vector-lowering requires auto, typed or scalar.");
                    Options.VectorLowering = value;
                    break;
                case "--vector-idioms=":
                    if (value is not ("on" or "off")) throw new ArgumentException("--vector-idioms requires on or off.");
                    Options.VectorIdioms = value == "on";
                    break;
                case "--cil-reference": Options.CilReferences.Add(Path.GetFullPath(value)); break;
                case "--embed-libc": Options.EmbedLibc = true; break;
                case "--system-library":
                    // A value with a directory names a file, which the bridge's link and the NativeAOT project take by
                    // its full path; a bare name is the dynamic loader's to find (-l:<name>).
                    Options.SystemLibraries.Add(value.IndexOfAny(['/', Path.DirectorySeparatorChar]) >= 0 ? Path.GetFullPath(value) : value);
                    break;
                case "--native-not-leaf":
                    if (value.Length == 0) throw new ArgumentException("--native-not-leaf requires the name of a native object's function.");
                    Options.NativeNotLeaf.Add(value);
                    break;
                case "--extension": ExtensionNames.Add(value); break;
                case "--native-kernels": KernelDirectories.Add(Path.GetFullPath(value)); break;
                case "--print-kernel-data=": KernelData = Path.GetFullPath(value); break;
                case "--list-extensions": ListExtensions = true; break;
                case "--print-llvm-imports": PrintLlvmImports = true; break;
                case "--write-launcher=": WriteLauncher = Path.GetFullPath(value); break;
                case "--write-aot-project=": WriteAotProject = Path.GetFullPath(value); Options.NativeAot = true; break;
                case "--install-extension": InstallExtension = Path.GetFullPath(value); break;
                case "--uninstall-extension": UninstallExtension = value; break;
                case "--nativeaot": Options.NativeAot = true; break;
                case "--readytorun": Options.ReadyToRun = value; break;
                case "--runtime-id": RuntimeId = value; break;
                case "--aot-project": AotProject = Path.GetFullPath(value); Options.NativeAot = true; break;
                case "--aot-optimize":
                    AotPreference = value;
                    if (AotPreference is not ("Balanced" or "Speed" or "Size")) throw new ArgumentException("--aot-optimize requires Balanced, Speed or Size.");
                    break;
                case "--aot-instruction-set":
                    AotInstructionSet = value;
                    if (AotInstructionSet is not ("baseline" or "x86-64-v2" or "x86-64-v3" or "native")) throw new ArgumentException("--aot-instruction-set requires baseline, x86-64-v2, x86-64-v3 or native.");
                    break;
                case "--aot-debug": AotDebug = true; break;
                case "--keep-ir": KeepIr = Path.GetFullPath(value); break;
                case "--trap-missing-arguments": Options.TrapMissingArguments = true; break;
                case "--diagnose-limits": Options.DiagnoseLimits = true; break;
                case "--report-simd": Options.ReportSimd = true; break;
                case "--check-indirect-calls": Options.CheckIndirectCalls = true; break;
                case "-v": Options.Verbose = true; Queries.Add("-v"); break;
                case "--driver-mode":
                    Driver = value switch
                    {
                        "gcc" or "clang" => "clang",
                        "g++" or "clang++" => "clang++",
                        "flang" => "flang",
                        _ => throw new ArgumentException($"--driver-mode requires gcc, g++, clang, clang++ or flang, not '{value}'.")
                    };
                    break;
                case "--version" or "-dumpmachine" or "-dumpversion" or "-print-search-dirs" or "-print-resource-dir" or "-print-target-triple" or "-print-file-name=" or "-print-prog-name=" or "-print-libgcc-file-name":
                    Queries.Add(argument.Text);
                    break;
                default: throw new InvalidOperationException($"option {spec.Name} is in the table as handled but not implemented.");
            }
        }
        if (linker.Count != 0)
        {
            // Trailing linker options have no archive to apply to, but must still be valid.
            ApplyLinker(linker, wholeArchive);
            linker.Clear();
        }
        Validate();
    }

    private bool ApplyLinker(List<string> linker, bool wholeArchive)
    {
        foreach (ParsedArgument argument in DriverOptions.ParseLinker(linker))
        {
            OptionSpec spec = argument.Spec!;
            switch (spec.For(Options.Runtime))
            {
                case Handling.Rejected:
                    throw new ArgumentException(DriverOptions.RejectionMessage(spec, "-Wl," + argument.Text, Options.Runtime));
                case Handling.Ignored:
                    notes?.Note(null, DriverOptions.IgnoredNote(spec, "-Wl," + argument.Text, Options.Runtime));
                    continue;
            }
            switch (spec.Name)
            {
                case "--whole-archive": wholeArchive = true; break;
                case "--no-whole-archive": wholeArchive = false; break;
                case "--version": LinkerVersion = true; break;
                case "--start-group" or "--end-group" or "-(" or "-)": break;
                default: throw new InvalidOperationException($"linker option {spec.Name} is in the table as handled but not implemented.");
            }
        }
        return wholeArchive;
    }

    private void Validate()
    {
        bool nativeAot = Options.NativeAot;
        if (nativeAot && (CompileOnly || Preprocess || DependencyOnly || SyntaxOnly || EmitLlvm || Options.Library))
            throw new ArgumentException("--nativeaot requires an executable link, not -c, -E, -S, --emit-llvm or -shared.");
        if (!nativeAot && (RuntimeId is not null || AotDebug || AotPreference != "Balanced" || AotInstructionSet is not null))
            throw new ArgumentException("NativeAOT output settings require --nativeaot.");
        if (Options.ReadyToRun is not null && (nativeAot || CompileOnly || Preprocess || DependencyOnly || SyntaxOnly || EmitLlvm || Options.Library))
            throw new ArgumentException("--readytorun requires an executable link to a JIT image, not --nativeaot, -c, -E, -S, --emit-llvm or -shared.");
        if (Options.ReadyToRun is string target && !Toolchain.ReadyToRunTargets.Contains(target))
            throw new ArgumentException($"--readytorun requires one of {string.Join(", ", Toolchain.ReadyToRunTargets)}.");
        if (Options.Runtime == "system" && Options.ReadyToRun is not (null or "linux-x64"))
            throw new ArgumentException("The current system ABI profile requires --readytorun linux-x64.");
        if (AotProject is not null && RuntimeId is not null)
            throw new ArgumentException("--aot-project takes no --runtime-id: the runtime identifier is chosen when the project is published (dotnet publish -r <rid>).");
        if (Options.Runtime != "system" && Options.SystemLibraries.Count != 0) throw new ArgumentException("--system-library requires --runtime=system.");
        if (Options.Runtime != "system" && Options.NativeNotLeaf.Count != 0)
            throw new ArgumentException("--native-not-leaf requires --runtime=system; a native kernel package marks such a function \"leaf\": false in its manifest (docs/user/native-kernels.md).");
        if (Options.EmbedLibc && (!Options.Library || Options.Runtime != "portable"))
            throw new ArgumentException("--embed-libc requires -shared in portable mode: it links the portable C library into a managed library.");
        if (isaAlias is (string aliasLevel, string flag))
        {
            if (Options.Isa == "wasm-simd128") throw new ArgumentException($"{flag} selects {aliasLevel}, which cannot be combined with --isa=wasm-simd128.");
            if (Options.Isa == "baseline" || aliasLevel == "x86-64-v3") Options.Isa = aliasLevel;
        }
        // x86-64-v3 code targets AVX2 hosts, where 256-bit vectors held whole run faster than as two halves (SV-06); a
        // --vector-width the command line gives wins.
        if (Options.Isa == "x86-64-v3" && !VectorWidthGiven) Options.VectorWidth = 256;
        if (PortableAbi.SysrootOverride is not null && Options.Runtime != "portable") throw new ArgumentException("--portable-sysroot requires --runtime=portable.");
        if (Options.Runtime == "system" && RuntimeId is not null && RuntimeId != "linux-x64")
            throw new ArgumentException("The current system ABI profile requires NativeAOT RID linux-x64.");
        // An extension that is not installed fails before anything runs, whether or not this invocation links.
        foreach (string name in ExtensionNames) Extensions.Find(name);
        // Native kernel packages are portable mode's: system mode links native objects and libraries itself (SV-15).
        if (KernelDirectories.Count != 0 && Options.Runtime == "system")
            throw new ArgumentException("--native-kernels is for portable mode; in system mode link the package's linux-x64 library with --system-library.");
        foreach (string directory in KernelDirectories)
        {
            KernelPackage package = KernelPackage.Read(directory);
            if (Options.KernelPackages.FirstOrDefault(other => other.Name == package.Name || other.Library == package.Library) is KernelPackage clash)
                throw new ArgumentException($"native kernel packages {clash.Directory} and {package.Directory} have the same name or library.");
            Options.KernelPackages.Add(package);
        }
        if (LinkerVersion && (Inputs.Count != 0 || Output is not null || CompileOnly || Preprocess || DependencyOnly || EmitLlvm || nativeAot || Options.Library))
            throw new ArgumentException("-Wl,--version is an informational query, not a link operation.");
    }
}

internal static class Driver
{
    /// <summary>-l names that are parts of the C library in both modes and need no archive.</summary>
    internal static readonly string[] CLibraryNames = ["c", "m", "pthread", "dl", "rt", "util", "crypt", "resolv"];

    /// <summary>-l names of the C++ and Fortran runtimes, which the portable sysroot supplies.</summary>
    internal static readonly string[] PortableRuntimeNames = ["c++", "c++abi", "stdc++", "supc++", "flang_rt.runtime", "FortranRuntime", "FortranDecimal"];

    internal static int Run(string[] arguments)
    {
        // The hidden --run-launcher <launcher> [arguments]: runs an executable output through its payload, with the
        // launcher's argv[0] and path, as the host layer starts one. The CMake toolchain runs configure probes and tests
        // with it on Windows, where neither the shell script nor cmd.exe /c with CMake's forward-slash paths can.
        if (arguments is ["--run-launcher", string launcherPath, .. string[] launcherArguments])
        {
            string launcher = Path.GetFullPath(launcherPath);
            if (!File.Exists(launcher) && OperatingSystem.IsWindows() && File.Exists(launcher + ".cmd")) launcher += ".cmd";
            string payload = Launchers.Payload(launcher) ?? throw new ArgumentException($"{launcherPath} is not an llvmnet launcher.");
            System.Diagnostics.ProcessStartInfo start = Launchers.Start(launcher, payload, launcherPath);
            foreach (string argument in launcherArguments) start.ArgumentList.Add(argument);
            using System.Diagnostics.Process process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException($"Cannot start {launcherPath}");
            process.WaitForExit();
            return process.ExitCode;
        }
        arguments = Toolchain.ExpandResponseFiles(arguments);
        string driver = Environment.GetEnvironmentVariable("LLVMNET_DRIVER") ?? "clang";
        List<ParsedArgument> parsed = DriverOptions.Parse(arguments);
        if (arguments.Length == 0 || parsed.Any(argument => argument.Is("--help")))
        {
            Console.Write(DriverOptions.Help(driver));
            return arguments.Length == 0 ? 2 : 0;
        }
        if (parsed.Any(argument => argument.Is("--print-driver-reference"))) { Console.Write(DriverOptions.Reference()); return 0; }
        if (parsed.Any(argument => argument.Is("--print-option-table"))) { Console.Write(DriverOptions.OptionTable()); return 0; }
        if (parsed.Any(argument => argument.Is("--print-host-limitations")))
        {
            // The services the portable host cannot provide, as the runtime declares them (scripts/limitations.py).
            foreach (string line in HostSyscalls.DescribeUnavailable()) Console.WriteLine(line);
            return 0;
        }
        if (parsed.Any(argument => argument.Is("--print-extension-kit")))
        {
            // What build-extensions.sh needs from the toolchain it runs with, in the repository, the toolchain package or
            // the dotnet tool (NX-12): the version stamped into an extension assembly, the runtime assembly it compiles
            // against, the default portable sysroot, and where the script itself and the template are.
            string kit = Path.Combine(Toolchain.Root, "share", "llvmnet", "extensions");
            if (!System.IO.Directory.Exists(kit)) kit = Path.Combine(Toolchain.Root, "scripts");
            string template = Path.Combine(Toolchain.Root, "share", "llvmnet", "templates", "native-extension");
            if (!System.IO.Directory.Exists(template)) template = Path.Combine(Toolchain.Root, "templates", "native-extension");
            Console.Write($"version {BuildInfo.Version}\nruntime {typeof(BuildInfo).Assembly.Location}\nsysroot {PortableAbi.Sysroot}\n" +
                $"kit {kit}\ntemplate {template}\n");
            return 0;
        }
        var invocation = new Invocation(parsed, driver);
        driver = invocation.Driver;
        if (invocation.ListExtensions) { Console.Write(Extensions.Listing()); return 0; }
        if (invocation.WriteLauncher is string launcherPayload)
        {
            if (invocation.Output is null || !File.Exists(launcherPayload))
                throw new ArgumentException("--write-launcher=<payload> needs an existing payload and -o <launcher>.");
            Toolchain.Launcher(Path.GetFullPath(invocation.Output), launcherPayload, windows: true);
            return 0;
        }
        if (invocation.WriteAotProject is string aotImage)
        {
            if (invocation.Output is null || !File.Exists(aotImage))
                throw new ArgumentException("--write-aot-project=<image> needs an existing image and -o <project directory>.");
            Console.WriteLine(Toolchain.AotProject(aotImage, Path.GetFullPath(invocation.Output), invocation.AotPreference, "", debug: false, []));
            return 0;
        }
        if (invocation.PrintLlvmImports) { Console.Write(string.Concat(LlvmNative.Imports.Select(name => name + "\n"))); return 0; }
        if (invocation.InstallExtension is not null) { Console.WriteLine(Extensions.Install(invocation.InstallExtension)); return 0; }
        if (invocation.UninstallExtension is not null) { Console.WriteLine(Extensions.Uninstall(invocation.UninstallExtension)); return 0; }
        CompilerOptions options = invocation.Options;
        if (!invocation.Frontend.Contains("-w")) options.Warnings = new Diagnostics(arguments);
        string clang = Toolchain.Executable("clang-22", "LLVMNET_CLANG");
        string flang = Toolchain.Executable("flang-22", "LLVMNET_FLANG");
        Toolchain.DryRun = invocation.DryRun;
        if (invocation.Queries.Count != 0 && (invocation.Queries.Count > 1 || invocation.Queries[0] != "-v" || invocation.Inputs.Count == 0))
        {
            // Frontend queries are answered by the selected frontend, as Clang answers them without compiling anything.
            string executable = driver == "flang" ? flang : clang;
            if (invocation.Queries.Contains("--version"))
            {
                Console.WriteLine($"llvmnet {BuildInfo.Version} (LLVM {Llvm.Version}; ABIs system-linux-x64-v1, {PortableAbi.Tag})");
                Console.WriteLine("Frontend follows:");
            }
            // In portable mode the frontend answers for the portable target (-dumpmachine prints its triple).
            List<string> target = options.Runtime == "portable" ? ["--target=" + PortableAbi.Triple] : [];
            // C++ queries go to clang in its g++ mode, as compilations do, so a toolchain needs no clang++ executable.
            if (driver == "clang++") target.Insert(0, "--driver-mode=g++");
            return Toolchain.Run(executable, [.. target, .. invocation.Queries.Where(query => query != "-v" || invocation.Inputs.Count == 0), .. invocation.Frontend], options.Verbose);
        }
        if (invocation.LinkerVersion)
        {
            Console.WriteLine("LLD-compatible llvmnet linker interface (LLVM 22.1.8; emits CIL, not native images)");
            return 0;
        }
        List<string> frontend = invocation.Frontend;
        // -v also has the frontend show its own commands and include search, which build systems read from `-E -v`
        // (Meson's include-directory probe; review 4.14, TC-26).
        if (options.Verbose && !frontend.Contains("-v")) frontend.Add("-v");
        if (options.Simd128)
            frontend.InsertRange(0, ["-D__LLVMNET_SIMD128__=1", "-I", Path.Combine(Toolchain.Root, "sysroot", "simd128", "include")]);
        List<LinkInput> inputs = invocation.Inputs;
        bool verbose = options.Verbose;
        // Preprocessing, dependency generation and -fsyntax-only run the frontend alone, with the mode's headers.
        if (invocation.Preprocess || invocation.DependencyOnly || invocation.SyntaxOnly)
        {
            List<string> preprocessing = [.. frontend];
            if (invocation.Preprocess) preprocessing.Add("-E");
            foreach (LinkInput input in inputs)
            {
                if (input.Language is not null) preprocessing.AddRange(["-x", input.Language]);
                preprocessing.Add(input.Path);
            }
            if (invocation.Output is not null)
                preprocessing.AddRange(["-o", invocation.Output]);
            bool fortranInput = driver == "flang" || inputs.Any(IsFortran);
            if (options.Runtime == "portable") preprocessing.InsertRange(0, PortableAbi.Arguments(frontend, fortranInput, driver == "clang++" || inputs.Any(IsCpp), options.Isa));
            else if (!fortranInput) preprocessing.InsertRange(0, ["-idirafter", Extensions.InterfaceInclude]);
            if (!fortranInput) preprocessing.InsertRange(0, IsaArguments(options.Isa));
            // Flang has its own driver; g++ mode is Clang's, for C++ under llvmnet-clang++.
            if (driver == "clang++" && !fortranInput) preprocessing.Insert(0, "--driver-mode=g++");
            return Toolchain.Run(fortranInput ? flang : clang, preprocessing, verbose, options.Runtime == "portable");
        }
        if (inputs.Count == 0 && invocation.Libraries.Count == 0)
            throw new ArgumentException("No input files.");
        if (invocation.CompileOnly && inputs.Count != 1 && invocation.Output is not null)
            throw new ArgumentException("Cannot use one -o with multiple inputs and -c.");

        string temporary = Path.Combine(Path.GetTempPath(), $"llvmnet-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporary);
        try
        {
            List<(string Path, bool WholeArchive)> bitcode = [];
            // System mode: native objects (assembled kernels) for the image's native library (SV-15).
            List<string> nativeInputs = [];
            Dictionary<string, string> assemblySources = [];
            string members = Path.Combine(temporary, "native-members");
            // Where the bitcode of each input starts: the -l libraries named before an input link before it (review 4.15).
            List<int> positions = [];
            foreach (LinkInput input in inputs)
            {
                positions.Add(bitcode.Count);
                string extension = Path.GetExtension(input.Path);
                if (input.Language is "assembler" or "assembler-with-cpp" || input.Language is null && extension is ".s" or ".S" or ".sx" or ".asm")
                {
                    string assembled = invocation.CompileOnly ? invocation.Output ?? Path.GetFileNameWithoutExtension(input.Path) + ".o" : Path.Combine(temporary, $"native{nativeInputs.Count}.o");
                    int assembly = Assemble(input, assembled, options, clang, frontend, verbose);
                    if (assembly != 0) return assembly;
                    if (!invocation.CompileOnly && !invocation.DryRun)
                    {
                        nativeInputs.Add(assembled);
                        assemblySources[assembled] = input.Path;
                    }
                    continue;
                }
                if (input.Language is null && IsNativeObject(input.Path))
                {
                    // A native object on the link line: system mode links it into the image's native library, and a
                    // portable link with a kernel package leaves it to the package, as it does archives' native members.
                    if (invocation.CompileOnly) throw new NotSupportedException($"-c needs a source, LLVM IR or a bitcode object; {input.Path} is a native object file.");
                    if (options.Runtime == "system") nativeInputs.Add(input.Path);
                    else if (options.KernelPackages.Count == 0)
                        throw new NotSupportedException($"{input.Path} is a native object file, such as assembled code; llvmnet links bitcode, and portable mode calls native code through a native kernel package (--native-kernels, docs/user/native-kernels.md); system mode (--runtime=system) links native objects into the image's native library.");
                    continue;
                }
                // A linker input is what its content says, as for a native linker: an archive named .so or .lib, say.
                if (input.Language is null && !SourceExtensions.Contains(extension) && !IsFortran(input))
                    extension = LinkerInputKind(input.Path) ?? extension;
                // -S on an object writes its textual IR, as for a .bc input: the object is LLVM IR (review 1.37, TC-26).
                bool objectAsIr = invocation.Textual && extension == ".o" && input.Language is null;
                bool ir = input.Language == "ir" || input.Language is null && extension is ".bc" or ".ll" || objectAsIr;
                if (extension is ".o" or ".a" && input.Language is null && !objectAsIr || ir && !invocation.CompileOnly)
                {
                    if (invocation.CompileOnly)
                    {
                        // -c on an object re-tags nothing: the object keeps the tag it has, which must match the mode.
                        if (extension == ".a") throw new NotSupportedException("-c requires a source, LLVM IR or an object, not an archive.");
                        string copy = invocation.Output ?? Path.GetFileNameWithoutExtension(input.Path) + ".o";
                        if (!invocation.DryRun) Llvm.Link([input.Path], [false], copy, options.AbiTag);
                        continue;
                    }
                    bitcode.Add((input.Path, input.WholeArchive && extension == ".a"));
                    continue;
                }
                bool fortran = driver == "flang" || IsFortran(input);
                bool cpp = driver == "clang++" || IsCpp(input);
                if (!fortran && input.Language is null && !SourceExtensions.Contains(extension) && !objectAsIr)
                    throw new NotSupportedException($"Unsupported input kind: {input.Path} (name the language with -x)");
                string destination = invocation.CompileOnly ? invocation.Output ?? Path.GetFileNameWithoutExtension(input.Path) + (invocation.Textual ? ".ll" : ".o") : Path.Combine(temporary, $"input{bitcode.Count}.bc");
                // -O1 unless the command line gives a level (ADR-11). The frontend then decides the vectorizers by the level,
                // as natively: -O2 and above run them, -O1 does not (the owner's SV-05 decision of 2026-11-05).
                List<string> command = ["-O1"];
                if (driver == "clang++" && !fortran) command.Add("--driver-mode=g++");
                // LLVM IR gets the mode's target and macros only; its headers and feature macros do not apply.
                if (options.Runtime == "portable") command.AddRange(ir ? PortableAbi.Arguments(frontend, true, false, "baseline") : PortableAbi.Arguments(frontend, fortran, cpp, options.Isa));
                // <llvmnet/ext.h> after the host's headers, so that it shadows nothing.
                else if (!fortran && !ir) command.AddRange(["-idirafter", Extensions.InterfaceInclude]);
                if (fortran)
                {
                    if (!invocation.ModuleDirectoryGiven)
                        command.AddRange(["-module-dir", invocation.CompileOnly ? Path.GetDirectoryName(Path.GetFullPath(destination))! : temporary]);
                }
                else
                    command.Add("-fno-stack-protector");
                if (!fortran && !ir) command.AddRange(IsaArguments(options.Isa));
                // Mixed-language builds pass Fortran module options to every input; Clang does not accept them.
                command.AddRange(fortran ? frontend : WithoutFortranOptions(frontend));
                command.AddRange(["-emit-llvm", invocation.Textual ? "-S" : "-c"]);
                // Clang tags a portable object itself, with the sysroot's stamp of the level (PortableAbi.AbiStamp). What
                // Flang compiles, LLVM IR, textual output and system-mode objects, whose target the command line can
                // change, are tagged below.
                string? stamp = options.Runtime == "portable" && !fortran && !ir && !invocation.Textual ? PortableAbi.AbiStamp(options.Isa) : null;
                if (stamp is not null) command.AddRange(["-Xclang", "-mlink-builtin-bitcode", "-Xclang", stamp]);
                if (input.Language is not null) command.AddRange(["-x", input.Language]);
                else if (objectAsIr) command.AddRange(["-x", "ir"]);
                command.AddRange([input.Path, "-o", destination]);
                int result = Toolchain.Run(fortran ? flang : clang, command, verbose, options.Runtime == "portable");
                if (result != 0)
                    return result;
                if (invocation.DryRun) continue;
                if (!File.Exists(destination))
                    throw new InvalidOperationException($"the frontend did not write {destination}; an option such as -fdriver-only or a -print query stops it before code generation.");
                bool warn = !frontend.Contains("-w");
                byte[]? written = stamp is not null || warn ? File.ReadAllBytes(destination) : null;
                if (stamp is null || !Tagged(written))
                {
                    try { Llvm.StampAbi(destination, options.AbiTag, options.Isa, invocation.Textual); }
                    catch (InvalidOperationException error)
                    {
                        throw new InvalidOperationException($"the frontend's output {destination} is not LLVM {(invocation.Textual ? "IR" : "bitcode")} ({error.Message}); an option such as --analyze, -emit-ast or --precompile changes what the frontend writes.");
                    }
                }
                if (warn) WarnX86Intrinsics(destination, written, options.Runtime == "system", options.Warnings ?? new Diagnostics(arguments));
                bitcode.Add((destination, false));
            }
            if (invocation.CompileOnly || invocation.DryRun)
                return 0;
            List<ExtensionPackage> extensions = [.. invocation.ExtensionNames.Select(Extensions.Find)];
            // The libraries link in their places among the inputs, as for a native linker: the order decides which of two
            // weak definitions --whole-archive links and the order of constructors (review 4.15, TC-26). The linker
            // extracts archive members after every object, wherever the archive is.
            positions.Add(bitcode.Count);
            int placed = 0;
            foreach ((string library, bool wholeArchive, int position) in invocation.Libraries)
            {
                // Parts of the C library in both modes; in portable mode the sysroot also supplies the C++ and Fortran runtimes.
                if (CLibraryNames.Contains(library) || options.Runtime == "portable" && PortableRuntimeNames.Contains(library))
                    continue;
                // -l:name names the file exactly; -lname looks for an archive, then for a native extension that answers the name.
                string? archive = FindLibrary(library, invocation.SearchPaths);
                if (archive is null && !library.StartsWith(':') && Extensions.ForLibrary(library) is ExtensionPackage extension)
                {
                    extensions.Add(extension);
                    continue;
                }
                if (archive is null)
                    throw new FileNotFoundException($"Cannot find LLVM bitcode archive {(library.StartsWith(':') ? library[1..] : $"lib{library}.a or lib{library}.so")} in the -L directories ({string.Join(", ", invocation.SearchPaths.DefaultIfEmpty("none given"))}), and no native extension answers -l{library}. Native libraries need --runtime=system with --system-library, or a native extension (llvmnet --list-extensions).");
                bitcode.Insert(positions[position] + placed++, (archive, wholeArchive));
            }
            // A native extension is a managed reference registered at start in portable mode, and its Linux libraries in
            // system mode, where generated bridges call them directly.
            extensions = [.. extensions.DistinctBy(extension => extension.Name)];
            Extensions.Require(extensions);
            foreach (ExtensionPackage extension in extensions)
            {
                if (options.Runtime == "system")
                {
                    if (extension.Linux.Count == 0) throw new InvalidOperationException($"native extension '{extension.Name}' names no Linux library for system mode.");
                    options.SystemLibraries.AddRange(extension.Linux.Except(options.SystemLibraries));
                    options.SystemExtensions.Add(extension);
                    continue;
                }
                options.CilReferences.Add(extension.Assembly);
                options.Extensions.Add(extension);
                if (File.Exists(extension.Wrappers)) bitcode.Add((extension.Wrappers, false));
            }
            // A library that embeds the C library (--embed-libc) exports the default-visibility definitions of its own
            // inputs, which a link of the inputs alone shows; what the C library adds to the link stays internal (XP-04).
            if (options.EmbedLibc)
            {
                if (bitcode.All(input => LinkerInputKind(input.Path) == ".a" && !input.WholeArchive))
                    throw new ArgumentException("Provide at least one explicit object or source as the link root, or -Wl,--whole-archive before an archive.");
                string inputsModule = Path.Combine(temporary, "library-inputs.bc");
                // Native members of the inputs' archives belong to a kernel package here as in the link below (review 1.37).
                Llvm.Link([.. bitcode.Select(input => input.Path)], [.. bitcode.Select(input => input.WholeArchive)], inputsModule, options.AbiTag,
                    nativeMembers: options.KernelPackages.Count != 0 || invocation.KernelData is not null || options.Runtime == "system");
                using (var inputsLinked = new LlvmModule(inputsModule))
                    options.EmbeddedExports = Llvm.ExportedDefinitions(inputsLinked.Handle);
                bitcode.Clear();
                bitcode.Add((inputsModule, false));
            }
            // Portable executables link musl's start object and the sysroot archives, in dependency order. Libraries do
            // not, unless they embed the C library: musl keeps per-process state (thread pointer, heap, stdio) that one
            // image per process must own. Nor does a relocatable link (-r), which combines the inputs for a later link.
            if (options.Runtime == "portable" && (!options.Library || options.EmbedLibc) && !invocation.Relocatable)
            {
                PortableAbi.RequireSysroot();
                if (invocation.StartFiles) bitcode.Add((PortableAbi.Library("crt1.o"), false));
                if (invocation.DefaultLibraries)
                    foreach (string archive in new[] { "libomp.a", "libflang_rt.runtime.a", "libc++.a", "libc++abi.a", "libc.a", "libclang_rt.builtins.a" })
                        if ((invocation.CxxLibraries || archive is not ("libc++.a" or "libc++abi.a")) && File.Exists(PortableAbi.Library(archive)))
                            bitcode.Add((PortableAbi.Library(archive), false));
            }
            // System executables take the Fortran runtime from flang-rt built against glibc, and compiler-rt's x86 CPU model
            // (__builtin_cpu_supports, target_clones), which the native libraries do not export; the C library is native.
            if (options.Runtime == "system" && !options.Library && !invocation.Relocatable && invocation.DefaultLibraries)
                foreach (string archive in new[] { "libflang_rt.runtime.a", "libclang_rt.builtins.a" })
                    if (Path.Combine(Toolchain.Root, "sysroot", "system-linux-x64-v1", "lib", archive) is string path && File.Exists(path))
                        bitcode.Add((path, false));
            // System mode links the native objects given on the command line and the native members of the archives
            // into the image's native library, and every symbol they reference stays in the bitcode link (SV-15).
            if (options.Runtime == "system")
            {
                Directory.CreateDirectory(members);
                foreach (string native in nativeInputs)
                    options.NativeObjects.AddRange(Llvm.NativeObjects(native, members).Select(item => item with { Source = assemblySources.GetValueOrDefault(native, native) }));
                foreach ((string path, _) in bitcode)
                    if (LinkerInputKind(path) == ".a")
                        options.NativeObjects.AddRange(Llvm.NativeObjects(path, members).Select(item => item with { Source = $"{path}({Path.GetFileName(item.Path).Split('-', 2)[^1]})" }));
            }
            HashSet<string> nativeDefined = [.. options.NativeObjects.SelectMany(native => native.Functions.Concat(native.Data))];
            string[] nativeReferences = [.. options.NativeObjects.SelectMany(native => native.Undefined).Where(name => !nativeDefined.Contains(name)).Distinct().Order(StringComparer.Ordinal)];
            string linked = Path.Combine(temporary, "linked.bc");
            // An executable's root is its entry point, which an archive member may define (gtest_main, Catch2's main),
            // as crt1.o's reference to main extracts it natively. A library or a relocatable object has no entry point.
            bool executable = !options.Library && !invocation.Relocatable;
            if (!executable && bitcode.All(input => LinkerInputKind(input.Path) == ".a" && !input.WholeArchive))
                throw new ArgumentException("Provide at least one explicit object or source as the link root, or -Wl,--whole-archive before an archive.");
            // An executable that uses a native extension also links the musl port's thread attachment, which the
            // extensions' reverse thunks need on threads a host library started (NX-08), and the constructor that turns
            // on locking at start for them. So does a library that embeds the C library, whose exports any .NET thread
            // may call. Other images link the attachment only through sigaction, for the signal thread's descriptor (LC-36).
            string[] threadAttachment = (executable && options.Extensions.Count != 0 || options.EmbedLibc) && options.Runtime == "portable" && invocation.DefaultLibraries
                ? ["__llvmnet_attach_thread", "__llvmnet_detach_thread", "__llvmnet_host_threads"] : [];
            // Data a kernel package shares with the program stays in the link even when only the package's code reads it.
            string[] dataNames = invocation.KernelData is null ? [] : [.. File.ReadAllLines(invocation.KernelData).Select(line => line.Trim()).Where(line => line.Length != 0)];
            string[] kernelData = [.. options.KernelPackages.SelectMany(package => package.Data), .. dataNames];
            Llvm.Link([.. bitcode.Select(input => input.Path)], [.. bitcode.Select(input => input.WholeArchive)], linked, options.AbiTag,
                executable && invocation.KernelData is null ? ["main", "_QQmain"] : [], [.. threadAttachment, .. kernelData, .. nativeReferences],
                nativeMembers: options.KernelPackages.Count != 0 || invocation.KernelData is not null || options.Runtime == "system");
            if (invocation.KernelData is not null)
            {
                using var dataModule = new LlvmModule(linked);
                string source = KernelDataSource(dataModule.Handle, dataNames);
                if (invocation.Output is null) Console.Write(source);
                else File.WriteAllText(invocation.Output, source);
                return 0;
            }
            // Files written here get their directory as the image does (review 1.31).
            if (invocation.KeepIr is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(invocation.KeepIr))!);
                File.Copy(linked, invocation.KeepIr, true);
            }
            string output = Path.GetFullPath(invocation.Output ?? (options.Library ? "a.dll" : invocation.Relocatable ? "a.o" : invocation.EmitLlvm ? "a.bc" : "a.out"));
            if (invocation.EmitLlvm)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                File.Copy(linked, output, true);
                return 0;
            }
            string lowered = Path.Combine(temporary, "lowered.bc");
            using (var prepared = new LlvmModule(linked))
            {
                Llvm.WrapVectorInvokes(prepared.Handle);
                Llvm.NarrowVectorIntegers(prepared.Handle);
                Llvm.ExpandVectorGeps(prepared.Handle);
                Llvm.ExpandCountTrailingZeroElements(prepared.Handle);
                // A constrained fmuladd becomes llvm.fmuladd before FMA functions fuse theirs (review 1.14).
                Llvm.LowerConstrainedFloatingPoint(prepared.Handle);
                Llvm.FuseMultiplyAdds(prepared.Handle);
                Llvm.RemoveTargetAttributes(prepared.Handle);
                if (Llvm.LLVMWriteBitcodeToFile(prepared.Handle, linked) != 0)
                    throw new IOException("Cannot write the legalized module.");
            }
            // The typed vector lowering keeps vector code whole, reductions included, and expands and scalarizes only the
            // functions it does not translate (VectorEmitter.Legalize); without it every vector operation becomes scalar code.
            if (options.Simd128 && !options.TypedVectors)
                throw new ArgumentException("--simd128 needs the typed vector lowering; it cannot be combined with --vector-lowering=scalar.");
            string scalarizer = options.TypedVectors ? "" : ",scalarizer<load-store>";
            string reductions = options.TypedVectors ? "" : "expand-reductions,";
            bool internalize = !options.Library || options.EmbedLibc;
            string passes = (internalize ? "internalize,globaldce," : "") + $"function(lower-constant-intrinsics,{reductions}scalarize-masked-mem-intrin{scalarizer}),globaldce,verify";
            List<string> optimization = [$"-passes={passes}", linked, "-o", lowered];
            if (options.EmbeddedExports is HashSet<string> exports)
            {
                // A file rather than a list on the command line: a library may export thousands of names.
                string publicApi = Path.Combine(temporary, "exports.txt");
                // The data a kernel package or a native object shares with the library stays too, hidden or not (review 1.37).
                File.WriteAllLines(publicApi, [.. exports.Order(StringComparer.Ordinal), .. EmbeddedLibcRoots,
                    .. options.KernelPackages.SelectMany(package => package.Data), .. nativeReferences]);
                optimization.Add("--internalize-public-api-file=" + publicApi);
            }
            if (!options.Library) optimization.Add("--internalize-public-api-list=main,_QQmain" + (options.Runtime == "portable"
                    ? ",__llvmnet_libc_main,__llvmnet_register_finalizer,__llvmnet_cxx_can_catch,__llvmnet_attach_thread,__llvmnet_detach_thread" : "") +
                string.Concat(options.KernelPackages.SelectMany(package => package.Data).Concat(nativeReferences).Select(data => "," + data)));
            int optimizeResult = Toolchain.Run(Toolchain.Executable("opt-22", "LLVMNET_OPT"), optimization, verbose);
            if (optimizeResult != 0)
                return optimizeResult;
            string linkedInput = linked;
            linked = lowered;
            using var module = new LlvmModule(linked);
            bool nativeAot = options.NativeAot;
            bool launcher = !nativeAot && !options.Library && !output.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
            string payloadDirectory = nativeAot ? Path.Combine(temporary, "payload") : launcher ? output + ".llvmnet" : Path.GetDirectoryName(output)!;
            Directory.CreateDirectory(payloadDirectory);
            string payload = nativeAot || launcher ? Path.Combine(payloadDirectory, "program.dll") : output;
            // An image of x86-64-v3 objects holds its 256-bit vectors whole, as the level's command line does (SV-06, SV-09).
            if (!invocation.VectorWidthGiven && Llvm.IsaLevels(module.Handle).Split(',').Contains("x86-64-v3")) options.VectorWidth = 256;
            var compiler = new CilCompiler(options);
            try
            {
                compiler.Compile(module.Handle, payload);
            }
            catch (CompilationError error)
            {
                // Keep the linked IR so the failure can be reproduced with "llvmnet <file> -o ...". NativeAOT creates the
                // output's directory only at the end; when the IR cannot be kept, the error is reported without it (review 1.31).
                string kept = output + ".failed.bc";
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
                    File.Copy(linkedInput, kept, true);
                    error.KeptIr = kept;
                }
                catch (Exception copy) when (copy is IOException or UnauthorizedAccessException)
                {
                }
                throw;
            }
            string levels = Llvm.IsaLevels(module.Handle);
            if (invocation.AotProject is not null)
            {
                Toolchain.AotProject(payload, invocation.AotProject, invocation.AotPreference, AotInstructionSet(invocation, levels, compiler.HasVectorCode, verbose), invocation.AotDebug, options.SystemLibraries, options.KernelPackages);
                return 0;
            }
            // A JIT image loads each identifier's kernel library from runtimes/<rid>/native/ beside it.
            if (!nativeAot)
                foreach (KernelPackage package in options.KernelPackages)
                    foreach ((string identifier, (string? shared, _)) in package.Runtimes)
                    {
                        if (shared is null) continue;
                        string native = Path.Combine(payloadDirectory, "runtimes", identifier, "native");
                        Directory.CreateDirectory(native);
                        File.Copy(shared, Path.Combine(native, Path.GetFileName(shared)), true);
                    }
            if (nativeAot) return Toolchain.NativeAot(payload, output, temporary, invocation.RuntimeId, invocation.AotPreference, AotInstructionSet(invocation, levels, compiler.HasVectorCode, verbose), verbose, invocation.AotDebug, options.SystemLibraries, options.KernelPackages);
            if (options.ReadyToRun is string rid && Toolchain.ReadyToRun(payload, rid, temporary, verbose) is int precompiled && precompiled != 0)
                return precompiled;
            if (launcher) Toolchain.Launcher(output, payload);
            return 0;
        }
        finally
        {
            Directory.Delete(temporary, true);
        }
    }

    /// <summary>
    /// The C source of a native kernel package's shared data (--print-kernel-data, SV-13), which the package's build
    /// compiles into its libraries, and of system mode's native objects' (SV-15), which llvmnet links into the image's
    /// native library: storage of each named variable the program's bitcode defines, with its size and
    /// alignment, declarations of those the package defines itself, and for each an accessor, llvmnet_kernel_data_&lt;name&gt;,
    /// that returns its address and through which the program uses the package's copy.
    /// </summary>
    internal static string KernelDataSource(nint module, IEnumerable<string> names)
    {
        // The names become C declarations, so a name that is not a C identifier would be compiled as code (review 2.1).
        if (names.FirstOrDefault(name => !KernelPackage.IsDataName(name)) is string invalid)
            throw new InvalidDataException($"shared data '{invalid}' is not a C identifier; a kernel package's data are named as C names them.");
        nint layout = Llvm.LLVMCreateTargetData(Llvm.LLVMGetDataLayoutStr(module));
        try
        {
            var source = new System.Text.StringBuilder("/* Generated by llvmnet --print-kernel-data: the data this kernel package shares with the program. */\n");
            foreach (string name in names)
            {
                nint global = Llvm.LLVMGetNamedGlobal(module, name);
                if (global != 0 && Llvm.LLVMGetInitializer(global) != 0)
                {
                    nint type = Llvm.LLVMGlobalGetValueType(global);
                    uint alignment = Math.Max(Llvm.LLVMGetAlignment(global), Llvm.LLVMABIAlignmentOfType(layout, type));
                    source.Append($"__attribute__((aligned({alignment}))) unsigned char {name}[{Math.Max(Llvm.LLVMABISizeOfType(layout, type), 1)}];\n");
                }
                else
                    source.Append($"extern unsigned char {name}[];\n");
                source.Append($"void *{KernelPackage.Accessor(name)}(void) {{ return {name}; }}\n");
            }
            return source.ToString();
        }
        finally { Llvm.LLVMDisposeTargetData(layout); }
    }

    /// <summary>
    /// ILC's instruction set: the one given, or for an x64 program with objects compiled at --isa=x86-64-v2 or x86-64-v3
    /// (the image's llvmnet.isa levels) the highest of them, which such a program requires as it does natively; for one
    /// with SIMD128 objects x86-64-v2, whose SSSE3 gives Vector128.Shuffle its pshufb (the owner's PF-08 decision of
    /// 2026-11-05), and for one with vector code x86-64-v2, whose SSE4.1 the vectorizers' widenings, multiplications and
    /// blends need (at the baseline dav1d decoded 1.26 times slower vectorized than scalar; the owner's SV-05 decision of
    /// 2026-11-05); otherwise the baseline, where SSE4.2 and AVX2 are only opportunistic sets that the helpers test at run
    /// time and the generic vector operations do not use.
    /// </summary>
    private static string AotInstructionSet(Invocation invocation, string levels, bool vectorCode, bool verbose)
    {
        if (invocation.AotInstructionSet is not null) return invocation.AotInstructionSet;
        if (!(invocation.RuntimeId ?? System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier).EndsWith("-x64", StringComparison.Ordinal)) return "baseline";
        string[] recorded = levels.Split(',');
        if (recorded.Contains("x86-64-v3")) return "x86-64-v3";
        if (recorded.Contains("x86-64-v2") || recorded.Contains("wasm-simd128")) return "x86-64-v2";
        if (!vectorCode) return "baseline";
        if (verbose) Console.Error.WriteLine("llvmnet: note: NativeAOT targets x86-64-v2 (SSE4.2), because the program has vector code; --aot-instruction-set baseline gives an executable for every x64 processor");
        return "x86-64-v2";
    }

    /// <summary>
    /// The frontend options of an ISA level for C and C++: x86-64-v2 selects SSE3 to SSE4.2 and POPCNT as -march does,
    /// x86-64-v3 also AVX, AVX2, FMA, F16C, BMI1, BMI2, LZCNT and MOVBE, with their macros, intrinsics and vectorizer
    /// costs, but not CMPXCHG16B, so that 16-byte atomics stay the library calls objects of every level share.
    /// </summary>
    private static List<string> IsaArguments(string isa) => isa is "x86-64-v2" or "x86-64-v3" ? ["-march=" + isa, "-mno-cx16"] : [];

    /// <summary>
    /// Whether what the frontend wrote is bitcode that carries the ABI tag, which Clang linked in with the sysroot's stamp
    /// (PortableAbi.AbiStamp): bitcode keeps metadata strings verbatim, so the flag's name is found without parsing the
    /// module. Anything else, as the output of an option that changes what the frontend writes, goes to Llvm.StampAbi,
    /// which tags it or reports what it is.
    /// </summary>
    private static bool Tagged(ReadOnlySpan<byte> content) =>
        content.Length > 4 && content[0] == (byte)'B' && content[1] == (byte)'C' && content[2] == 0xC0 && content[3] == 0xDE && content.IndexOf("llvmnet.abi"u8) >= 0;

    /// <summary>
    /// Warns, when the unit is compiled, about each x86 target intrinsic the backend does not translate
    /// (FunctionEmitter.TranslatesX86Intrinsic): such intrinsics come from SSE and AVX code paths, which system mode's
    /// native feature macros select, and the translation rejects them only at the final link. A warning, not an error:
    /// the link drops unreferenced functions, and library code often holds such a function that few programs reach
    /// (flang-rt's floating-point exception accessors read MXCSR). Bitcode keeps symbol names verbatim in its string
    /// table, so a unit without the prefix is not parsed: <paramref name="content"/> is what the frontend wrote.
    /// </summary>
    private static void WarnX86Intrinsics(string path, ReadOnlySpan<byte> content, bool system, Diagnostics diagnostics)
    {
        if (content.IndexOf("llvm.x86."u8) < 0) return;
        using var module = new LlvmModule(path);
        foreach (nint function in Llvm.Functions(module.Handle))
        {
            string name = Llvm.Name(function);
            if (!name.StartsWith("llvm.x86.", StringComparison.Ordinal) || FunctionEmitter.TranslatesX86Intrinsic(name)) continue;
            for (nint use = Llvm.LLVMGetFirstUse(function); use != 0; use = Llvm.LLVMGetNextUse(use))
            {
                nint call = Llvm.LLVMGetUser(use);
                if (Llvm.LLVMIsAInstruction(call) == 0) continue;
                nint caller = Llvm.LLVMGetBasicBlockParent(Llvm.LLVMGetInstructionParent(call));
                string? location = Llvm.DebugLocation(call) ?? Llvm.DebugLocation(caller);
                diagnostics.Warning(location, FunctionEmitter.X86IntrinsicMessage(name, system, compiling: true));
                diagnostics.Note(null, $"in function '{Llvm.Demangle(Llvm.Name(caller))}'{(location is null ? " (compile with -g or -gline-tables-only for source locations)" : "")}");
                break;
            }
        }
    }

    private static List<string> WithoutFortranOptions(List<string> arguments)
    {
        List<string> result = [];
        for (int index = 0; index < arguments.Count; index++)
        {
            if (arguments[index] is "-module-dir" or "-J" or "-fintrinsic-modules-path") { index++; continue; }
            if (arguments[index].StartsWith("-J", StringComparison.Ordinal) || arguments[index].StartsWith("-fintrinsic-modules-path", StringComparison.Ordinal)) continue;
            result.Add(arguments[index]);
        }
        return result;
    }

    private static readonly HashSet<string> SourceExtensions = new(StringComparer.Ordinal) { ".c", ".cc", ".cpp", ".cxx", ".C", ".i", ".ii", ".ll", ".bc" };

    /// <summary>
    /// What a library that embeds the C library keeps besides its exports: the start object's initializer and finalizer
    /// registration, libc++abi's catch matcher and the musl port's thread attachment, which the image calls by name.
    /// </summary>
    private static readonly string[] EmbeddedLibcRoots = ["__llvmnet_libc_init", "__llvmnet_register_finalizer", "__llvmnet_cxx_can_catch", "__llvmnet_attach_thread", "__llvmnet_detach_thread"];

    /// <summary>Whether a file is a native object (ELF, COFF or Mach-O), by its content.</summary>
    internal static bool IsNativeObject(string path)
    {
        Span<byte> magic = stackalloc byte[20];
        int read;
        try
        {
            using FileStream stream = File.OpenRead(path);
            read = stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        // ELF: the relocatable type (1) at offset 16; Mach-O's 64- and 32-bit magic with the object type (MH_OBJECT, 1) at
        // offset 12, not a library or an executable (review 1.37, TC-26); COFF objects for x64 and ARM64.
        if (read >= 18 && magic[..4].SequenceEqual((ReadOnlySpan<byte>)[0x7F, (byte)'E', (byte)'L', (byte)'F'])) return magic[16] == 1 && magic[17] == 0;
        if (read >= 4 && (magic[..4].SequenceEqual((ReadOnlySpan<byte>)[0xCF, 0xFA, 0xED, 0xFE]) || magic[..4].SequenceEqual((ReadOnlySpan<byte>)[0xCE, 0xFA, 0xED, 0xFE])))
            return read >= 16 && magic[12..16].SequenceEqual((ReadOnlySpan<byte>)[1, 0, 0, 0]);
        return read >= 2 && (magic[..2].SequenceEqual((ReadOnlySpan<byte>)[0x64, 0x86]) || magic[..2].SequenceEqual((ReadOnlySpan<byte>)[0x64, 0xAA]));
    }

    /// <summary>
    /// Assembles an assembly source natively (SV-15): .s and .S (and -x assembler, assembler-with-cpp) with Clang for
    /// x86-64 Linux, with the command line's preprocessor and target options, and .asm with nasm (elf64, its -I and -D
    /// options). Only system mode links native objects; portable mode calls assembly through a kernel package.
    /// </summary>
    private static int Assemble(LinkInput input, string destination, CompilerOptions options, string clang, List<string> frontend, bool verbose)
    {
        if (options.Runtime != "system")
            throw new NotSupportedException($"{input.Path} is assembly, which llvmnet does not translate; portable mode calls assembled code through a native kernel package (--native-kernels, docs/user/native-kernels.md), and system mode (--runtime=system) links it into the image's native library.");
        if (input.Language is null && Path.GetExtension(input.Path) == ".asm")
        {
            List<string> nasm = ["-f", "elf64"];
            for (int index = 0; index < frontend.Count; index++)
            {
                string argument = frontend[index];
                string? value = argument is "-I" or "-D" && index + 1 < frontend.Count ? frontend[++index] : argument.Length > 2 && argument[0] == '-' && argument[1] is 'I' or 'D' ? argument[2..] : null;
                if (value is null) continue;
                nasm.Add((argument[1] == 'I' ? "-I" : "-D") + (argument[1] == 'I' && !value.EndsWith('/') ? value + "/" : value));
            }
            nasm.AddRange([input.Path, "-o", destination]);
            return Toolchain.Run(Toolchain.Executable("nasm", "LLVMNET_NASM"), nasm, verbose);
        }
        List<string> command = ["--target=x86_64-linux-gnu", "-c", .. WithoutFortranOptions(frontend)];
        if (input.Language is not null) command.AddRange(["-x", input.Language]);
        command.AddRange([input.Path, "-o", destination]);
        return Toolchain.Run(clang, command, verbose);
    }

    /// <summary>
    /// The archive <c>-l&lt;name&gt;</c> links: in each -L directory in order, lib&lt;name&gt;.a, then lib&lt;name&gt;.so when it is
    /// an archive of bitcode, as llvmnet's CMake platform builds a SHARED library (review 1.22, TC-26); a native
    /// lib&lt;name&gt;.so is passed over. <c>-l:&lt;file&gt;</c> names the file exactly.
    /// </summary>
    internal static string? FindLibrary(string library, IEnumerable<string> directories)
    {
        foreach (string directory in directories)
        {
            if (library.StartsWith(':'))
            {
                if (File.Exists(Path.Combine(directory, library[1..]))) return Path.Combine(directory, library[1..]);
                continue;
            }
            string archive = Path.Combine(directory, $"lib{library}.a"), shared = Path.Combine(directory, $"lib{library}.so");
            if (File.Exists(archive)) return archive;
            if (LinkerInputKind(shared) == ".a") return shared;
        }
        return null;
    }

    /// <summary>
    /// What a file whose extension names no language is, read from its content: Clang hands such a file to the linker,
    /// so llvmnet links it when it is an LLVM bitcode object (".o") or an archive (".a"), whatever its name. CMake's
    /// Generic platform, for one, names objects <c>.obj</c>, and Chromium's toolchains archives <c>.so</c> or <c>.lib</c>.
    /// </summary>
    internal static string? LinkerInputKind(string path)
    {
        Span<byte> magic = stackalloc byte[8];
        int read;
        try
        {
            using FileStream stream = File.OpenRead(path);
            read = stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        if (read == 8 && (magic.SequenceEqual("!<arch>\n"u8) || magic.SequenceEqual("!<thin>\n"u8))) return ".a";
        // Raw bitcode starts with 'BC' 0xC0DE; the bitcode wrapper header with the little-endian word 0x0B17C0DE.
        if (read >= 4 && (magic[..4].SequenceEqual((ReadOnlySpan<byte>)[0x42, 0x43, 0xC0, 0xDE]) ||
                          magic[..4].SequenceEqual((ReadOnlySpan<byte>)[0xDE, 0xC0, 0x17, 0x0B]))) return ".o";
        return null;
    }

    private static bool IsFortran(LinkInput input) => input.Language is "f95" or "f95-cpp-input" ||
        input.Language is null && Path.GetExtension(input.Path).ToLowerInvariant() is ".f" or ".for" or ".f90" or ".f95" or ".f03" or ".f08";
    private static bool IsCpp(LinkInput input) => input.Language is "c++" or "c++-header" or "c++-cpp-output" or "objective-c++" ||
        input.Language is null && Path.GetExtension(input.Path) is ".cc" or ".cpp" or ".cxx" or ".C" or ".ii";
}
