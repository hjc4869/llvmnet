namespace LlvmNet.UnitTests;

/// <summary>Option combinations the driver must reject before invoking any frontend.</summary>
public sealed class DriverTests
{
    [Theory]
    [InlineData("--nativeaot", "-c", "input.c")]
    [InlineData("--aot-debug", "input.c")]
    [InlineData("--runtime=invalid", "input.c")]
    [InlineData("--runtime=portable", "--system-library", "libc.so.6", "input.c")]
    [InlineData("--runtime=portable", "--native-not-leaf=call_cb", "input.c")]
    [InlineData("--runtime=system", "--native-not-leaf=", "input.c")]
    [InlineData("--runtime=system", "--nativeaot", "--runtime-id", "win-x64", "input.c")]
    [InlineData("--aot-instruction-set", "fastest", "input.c")]
    public void InvalidCombinationsAreRejected(params string[] arguments) =>
        Assert.Throws<ArgumentException>(() => Driver.Run(arguments));

    [Theory]
    [InlineData("'-rdynamic' is not accepted: a program's own symbols", "-rdynamic", "input.c")]
    [InlineData("'-Wl,--export-dynamic' is not accepted", "-Wl,--export-dynamic", "input.c")]
    [InlineData("'-Wl,--wrap=malloc' is not accepted: llvmnet links LLVM bitcode", "-Wl,-rpath,/opt,--wrap=malloc", "input.c")]
    [InlineData("'-Wl,-T' is not accepted", "-Xlinker", "-T", "-Xlinker", "script.ld", "input.c")]
    [InlineData("'-Wa,-mbig-obj' is not accepted: there is no assembler step", "-Wa,-mbig-obj", "input.c")]
    [InlineData("'-fsanitize=address' is not accepted: the sanitizer runtimes", "-fsanitize=address", "input.c")]
    [InlineData("'-m32' is not accepted in portable mode", "--runtime=portable", "-m32", "input.c")]
    [InlineData("'--target=x86_64-linux-gnu' is not accepted in portable mode", "--runtime=portable", "--target=x86_64-linux-gnu", "input.c")]
    [InlineData("'-static' is not accepted in system mode", "--runtime=system", "-static", "input.c")]
    [InlineData("'-o' requires a value (<file>)", "-o")]
    [InlineData("'-Wl,-rpath' requires a value", "-Wl,-rpath", "input.c")]
    [InlineData("--driver-mode requires gcc, g++, clang, clang++ or flang", "--driver-mode=rustc", "input.c")]
    [InlineData("'--native-import' is not accepted: it was removed", "--runtime=system", "--native-import", "abs=libc.so.6!abs", "input.c")]
    public void UnsupportedOptionsFailWithAReason(string expected, params string[] arguments)
    {
        var error = Assert.Throws<ArgumentException>(() => Driver.Run(arguments));
        Assert.Contains(expected, error.Message);
    }

    [Theory]
    [InlineData("--target=x86_64-unknown-none")]
    [InlineData("-target", "x86_64-unknown-none")]
    public void NamingThePortableTargetChangesNothing(params string[] target)
    {
        // Build systems pass back what -dumpmachine reported; in portable mode that is the portable triple itself.
        var invocation = new Invocation(DriverOptions.Parse(["--runtime=portable", .. target, "input.c"]), "clang");
        Assert.Empty(invocation.Frontend);
        Assert.Single(invocation.Inputs);
        Assert.Throws<ArgumentException>(() => new Invocation(DriverOptions.Parse(["--runtime=portable", "--target=x86_64-pc-linux-gnu", "input.c"]), "clang"));
    }

    /// <summary>-pthread, -stdlib= and -mtune= reach Clang in system mode and have no effect in portable mode, as their
    /// help says (review 1.5, TC-26: the two columns were swapped).</summary>
    [Theory]
    [InlineData("system", true)]
    [InlineData("portable", false)]
    public void ModeSpecificFrontendOptionsFollowTheirHelp(string runtime, bool forwarded)
    {
        foreach (string option in new[] { "-pthread", "-stdlib=libc++", "-mtune=znver4" })
        {
            var invocation = new Invocation(DriverOptions.Parse(["--runtime=" + runtime, option, "input.c"]), "clang");
            Assert.Equal(forwarded, invocation.Frontend.Contains(option));
        }
    }

    [Fact]
    public void FilesThatNameNoLanguageAreLinkedByTheirContent()
    {
        string directory = Directory.CreateTempSubdirectory("llvmnet-inputs-").FullName;
        try
        {
            string bitcode = Path.Combine(directory, "object.obj"), wrapped = Path.Combine(directory, "wrapped.obj");
            string archive = Path.Combine(directory, "library.lib"), text = Path.Combine(directory, "notes.txt");
            string thin = Path.Combine(directory, "libthin.so"), misnamed = Path.Combine(directory, "object.a");
            File.WriteAllBytes(bitcode, [0x42, 0x43, 0xC0, 0xDE, 0x35, 0x14, 0x00, 0x00]);
            File.WriteAllBytes(wrapped, [0xDE, 0xC0, 0x17, 0x0B, 0x00, 0x00, 0x00, 0x00]);
            File.WriteAllText(archive, "!<arch>\n");
            File.WriteAllText(thin, "!<thin>\n");
            File.Copy(bitcode, misnamed);
            File.WriteAllText(text, "not an object");
            Assert.Equal(".o", Driver.LinkerInputKind(bitcode));
            Assert.Equal(".o", Driver.LinkerInputKind(wrapped));
            Assert.Equal(".a", Driver.LinkerInputKind(archive));
            Assert.Equal(".a", Driver.LinkerInputKind(thin));
            Assert.Equal(".o", Driver.LinkerInputKind(misnamed));
            Assert.Null(Driver.LinkerInputKind(text));
            Assert.Null(Driver.LinkerInputKind(Path.Combine(directory, "missing.obj")));
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>-l&lt;name&gt; finds lib&lt;name&gt;.a, or lib&lt;name&gt;.so when that is an archive of bitcode, as llvmnet's CMake
    /// platform builds a SHARED library; a native lib&lt;name&gt;.so is passed over (review 1.22, TC-26).</summary>
    [Fact]
    public void LibrariesAreFoundAsArchivesUnderEitherName()
    {
        string directory = Directory.CreateTempSubdirectory("llvmnet-libraries-").FullName;
        try
        {
            string native = Directory.CreateDirectory(Path.Combine(directory, "native")).FullName;
            string bitcode = Directory.CreateDirectory(Path.Combine(directory, "bitcode")).FullName;
            File.WriteAllBytes(Path.Combine(native, "libz.so"), [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0]);
            File.WriteAllText(Path.Combine(bitcode, "libz.so"), "!<arch>\n");
            Assert.Equal(Path.Combine(bitcode, "libz.so"), Driver.FindLibrary("z", [native, bitcode]));
            File.WriteAllText(Path.Combine(bitcode, "libz.a"), "!<arch>\n");
            Assert.Equal(Path.Combine(bitcode, "libz.a"), Driver.FindLibrary("z", [native, bitcode]));
            Assert.Equal(Path.Combine(native, "libz.so"), Driver.FindLibrary(":libz.so", [native, bitcode]));
            Assert.Null(Driver.FindLibrary("z", [native]));
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>A native object is an ELF or Mach-O relocatable object or a COFF object: a Mach-O library or executable is
    /// not one (review 1.37, TC-26).</summary>
    [Theory]
    [InlineData(new byte[] { 0xCF, 0xFA, 0xED, 0xFE, 0x0C, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 0xCF, 0xFA, 0xED, 0xFE, 0x0C, 0, 0, 1, 0, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 0xCF, 0xFA, 0xED, 0xFE, 0x0C, 0, 0, 1, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0x3E, 0 }, true)]
    [InlineData(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0x3E, 0 }, false)]
    public void NativeObjectsAreRelocatable(byte[] header, bool native)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, header);
            Assert.Equal(native, Driver.IsNativeObject(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("-o", "x", new[] { "-o" }, new[] { "x" })]
    [InlineData("-ox", "x", new[] { "-o" }, new[] { "x" })]
    [InlineData("--runtime=system", "system", new[] { "--runtime" }, new[] { "system" })]
    [InlineData("--runtime", "system", new[] { "--runtime" }, new[] { "system" })]
    [InlineData("-include", "f.h", new[] { "-include" }, new[] { "f.h" })]
    [InlineData("-object-file-name=x", "x", new[] { "-object-file-name=" }, new[] { "x" })]
    [InlineData("-Wl,-rpath,/opt", "-rpath,/opt", new[] { "-Wl," }, new[] { "-rpath,/opt" })]
    [InlineData("-l:libx.a", ":libx.a", new[] { "-l" }, new[] { ":libx.a" })]
    [InlineData("-Xarch_x86_64", "-foo", new[] { "-Xarch_" }, new[] { "x86_64\0-foo" })]
    public void OptionsAreMatchedByTheTable(string first, string second, string[] names, string[] values)
    {
        var parsed = DriverOptions.Parse([first, second]);
        Assert.Equal(names, parsed.Where(argument => argument.Spec is not null).Select(argument => argument.Spec!.Name).Take(names.Length));
        Assert.Equal(values, parsed.Where(argument => argument.Spec is not null).Select(argument => argument.Value).Take(values.Length));
    }

    /// <summary>The highest level the command line names applies, whatever the order of --isa and the x86 feature flags,
    /// and a flag never combines with --isa=wasm-simd128 (review 1.33, TC-26).</summary>
    [Theory]
    [InlineData("x86-64-v3", "-mavx2", "--isa=baseline")]
    [InlineData("x86-64-v3", "--isa=baseline", "-mavx2")]
    [InlineData("x86-64-v3", "-mavx2", "--isa=x86-64-v2")]
    [InlineData("x86-64-v3", "--isa=x86-64-v3", "-msse4.2")]
    [InlineData("x86-64-v3", "-msse4.2", "--isa=x86-64-v3")]
    [InlineData("x86-64-v2", "-msse4.2", "--isa=baseline")]
    [InlineData(null, "-mavx2", "--isa=wasm-simd128")]
    [InlineData(null, "--isa=wasm-simd128", "-mavx2")]
    [InlineData(null, "-msse4.2", "--simd128")]
    public void IsaLevelsDoNotDependOnOrder(string? level, string first, string second)
    {
        string[] arguments = ["--runtime=portable", first, second, "input.c"];
        if (level is null)
        {
            Assert.Contains("cannot be combined with --isa=wasm-simd128", Assert.Throws<ArgumentException>(() => new Invocation(DriverOptions.Parse(arguments), "clang")).Message);
            return;
        }
        Assert.Equal(level, new Invocation(DriverOptions.Parse(arguments), "clang").Options.Isa);
    }

    /// <summary>A --system-library value with a directory names a file, which the bridge's link and the NativeAOT project
    /// get as a full path; a bare name stays for the loader to find (review 1.19, TC-26).</summary>
    [Theory]
    [InlineData("./libfoo.so", true)]
    [InlineData("lib/libfoo.so", true)]
    [InlineData("/opt/lib/libfoo.so", true)]
    [InlineData("libfoo.so.1", false)]
    public void SystemLibraryPathsAreMadeFull(string library, bool path)
    {
        var invocation = new Invocation(DriverOptions.Parse(["--runtime=system", "--system-library", library, "input.c"]), "clang");
        Assert.Equal(path ? Path.GetFullPath(library) : library, Assert.Single(invocation.Options.SystemLibraries));
    }

    /// <summary>--native-not-leaf names native objects' functions that keep the GC transition, in either spelling and
    /// as often as given (SA-15).</summary>
    [Fact]
    public void NativeNotLeafCollectsItsSymbols()
    {
        var invocation = new Invocation(DriverOptions.Parse(["--runtime=system", "--native-not-leaf=call_cb", "--native-not-leaf", "dsp_wait", "--native-not-leaf=call_cb", "input.c"]), "clang");
        Assert.Equal(["call_cb", "dsp_wait"], invocation.Options.NativeNotLeaf.Order(StringComparer.Ordinal));
    }

    /// <summary>A joined-and-separate option reaches the frontend as the two arguments it was given (review 1.11, TC-26).</summary>
    [Theory]
    [InlineData("-Xarch_x86_64", "-Wall")]
    [InlineData("-Xopenmp-target=x86_64-pc-linux-gnu", "-march=znver4")]
    public void JoinedAndSeparateOptionsAreForwardedAsGiven(string option, string value)
    {
        var invocation = new Invocation(DriverOptions.Parse(["--runtime=system", option, value, "input.c"]), "clang");
        Assert.Equal([option, value], invocation.Frontend);
    }

    [Fact]
    public void EveryTableRowIsDocumentedOnce()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (OptionSpec spec in DriverOptions.Table)
        {
            Assert.True(names.Add(spec.Name), $"{spec.Name} appears twice");
            Assert.True(spec.Group == DriverOptions.Hidden || spec.Help.Length > 0 || spec.Note is { Length: > 0 }, $"{spec.Name} has no help or note");
            Assert.True(spec.Portable != Handling.Rejected && spec.System != Handling.Rejected || spec.Note is { Length: > 0 }, $"{spec.Name} is rejected without a reason");
            Assert.True(spec.Portable != Handling.Ignored && spec.System != Handling.Ignored || spec.Note is { Length: > 0 }, $"{spec.Name} is ignored without a note");
            Assert.Contains(spec.Group, DriverOptions.Groups.Append(DriverOptions.Hidden));
        }
        Assert.Contains("--runtime", DriverOptions.Help("clang"));
        Assert.Contains("| `-Wl,--whole-archive` |", DriverOptions.Reference());
    }

    /// <summary>Every argument after -- is an input, as in Clang; one that starts with - reaches the frontend as a path
    /// (review 4.15, TC-26).</summary>
    [Fact]
    public void ArgumentsAfterDoubleDashAreInputs()
    {
        var invocation = new Invocation(DriverOptions.Parse(["-c", "--", "-file.c", "-", "-o", "x.c"]), "clang");
        Assert.Equal(["./-file.c", "-", "./-o", "x.c"], invocation.Inputs.Select(input => input.Path));
        Assert.Null(invocation.Output);
    }

    /// <summary>The linker's other spellings of the options llvmnet ignores are ignored too: -z and -h joined to their value,
    /// and --rpath, --rpath-link and --soname with two dashes (review 4.15, TC-26).</summary>
    [Theory]
    [InlineData("-zrelro")]
    [InlineData("-z", "now")]
    [InlineData("-hlibx.so.1")]
    [InlineData("-h", "libx.so.1")]
    [InlineData("--rpath=/opt/lib")]
    [InlineData("--rpath", "/opt/lib")]
    [InlineData("--rpath-link=/opt/lib")]
    [InlineData("--rpath-link", "/opt/lib")]
    [InlineData("--soname=libx.so.1")]
    [InlineData("--soname", "libx.so.1")]
    public void LinkerAliasesAreIgnored(params string[] arguments)
    {
        ParsedArgument parsed = Assert.Single(DriverOptions.ParseLinker(arguments));
        Assert.Equal(Handling.Ignored, parsed.Spec!.Portable);
        if (arguments.Length == 2) Assert.Equal(arguments[1], parsed.Value);
        _ = new Invocation(DriverOptions.Parse(["-Wl," + string.Join(',', arguments), "input.o"]), "clang");
    }

    /// <summary>A -l library keeps its place among the inputs, with the --whole-archive state where it is named (review
    /// 4.15, TC-26).</summary>
    [Fact]
    public void LibrariesKeepTheirPlaceAmongInputs()
    {
        var invocation = new Invocation(DriverOptions.Parse(["-L.", "-Wl,--whole-archive", "-lfoo", "-Wl,--no-whole-archive", "a.o", "-lbar", "b.o"]), "clang");
        Assert.Equal([("foo", true, 0), ("bar", false, 1)], invocation.Libraries);
    }

    [Fact]
    public void FrontendSeparateValueOptionsAreKnown()
    {
        // The generated frontend lists are consulted after the hand-written rows, so no value becomes an input.
        var parsed = DriverOptions.Parse(["-Xclang", "-foo", "-isystem", "dir", "input.c"]);
        Assert.Equal(["input.c"], parsed.Where(argument => argument.Spec is null).Select(argument => argument.Text));
        Assert.All(parsed.Where(argument => argument.Spec is not null), argument => Assert.Equal(Handling.Forwarded, argument.Spec!.Portable));
    }
}
