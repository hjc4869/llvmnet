using System.Xml.Linq;

namespace LlvmNet.UnitTests;

public sealed class ToolchainTests
{
    [Fact]
    public void ResponseFileTokens() =>
        Assert.Equal(["-DNAME=a b", "single quoted", @"back\slash", "x", "y z"],
            Toolchain.Tokenize("\"-DNAME=a b\" 'single quoted'  back\\\\slash\n x y\\ z"));

    [Fact]
    public void UnclosedQuoteIsRejected() => Assert.Throws<ArgumentException>(() => Toolchain.Tokenize("\"open"));

    [Fact]
    public void ResponseFilesExpandRecursivelyAndRejectCycles()
    {
        string directory = Directory.CreateTempSubdirectory("llvmnet-unit-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "outer.rsp"), "-O2 @inner.rsp -c");
            File.WriteAllText(Path.Combine(directory, "inner.rsp"), "-DX=1");
            Assert.Equal(["-O2", "-DX=1", "-c", "main.c"], Toolchain.ExpandResponseFiles(["@outer.rsp", "main.c"], directory));
            File.WriteAllText(Path.Combine(directory, "inner.rsp"), "@outer.rsp");
            Assert.Throws<ArgumentException>(() => Toolchain.ExpandResponseFiles(["@outer.rsp"], directory));
            // An @ argument that names no file stays as it is, as Clang and GCC leave it (review 4.13, TC-26).
            Assert.Equal(["-o", "@out.o", "@", "@missing.rsp", "@."], Toolchain.ExpandResponseFiles(["-o", "@out.o", "@", "@missing.rsp", "@."], directory));
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>
    /// On Windows a portable tool gets its paths in the program's form; which arguments are paths does not depend on the
    /// host, so a marking converter shows them (review 1.26, TC-26): the separate value of -D is a macro, -object-file-name=
    /// is not -o, and a prefix map has a path on each side.
    /// </summary>
    [Theory]
    [InlineData(new[] { "-D", "MSG=\"a\\nb\"", "-U", "C:\\x" }, new[] { "-D", "MSG=\"a\\nb\"", "-U", "C:\\x" })]
    [InlineData(new[] { "-DNAME=C:\\x", "-x", "c", "a.c" }, new[] { "-DNAME=C:\\x", "-x", "c", "<a.c>" })]
    [InlineData(new[] { "-I", "C:\\inc", "-IC:\\inc", "-o", "out.o", "-oout.o" }, new[] { "-I", "<C:\\inc>", "-I<C:\\inc>", "-o", "<out.o>", "-o<out.o>" })]
    [InlineData(new[] { "-object-file-name=C:\\o.o" }, new[] { "-object-file-name=<C:\\o.o>" })]
    [InlineData(new[] { "-ffile-prefix-map=C:\\src=D:\\out", "-fdebug-prefix-map=C:\\a=" }, new[] { "-ffile-prefix-map=<C:\\src>=<D:\\out>", "-fdebug-prefix-map=<C:\\a>=<>" })]
    [InlineData(new[] { "-Xclang", "-mlink-builtin-bitcode", "-Xclang", "C:\\abi.bc", "@C:\\r.rsp" }, new[] { "-Xclang", "-mlink-builtin-bitcode", "-Xclang", "<C:\\abi.bc>", "@<C:\\r.rsp>" })]
    public void ProgramArgumentsConvertOnlyPaths(string[] arguments, string[] expected) =>
        Assert.Equal(expected, Toolchain.ProgramArguments(arguments, path => $"<{path}>"));

    /// <summary>
    /// Launchers name their payload relative to themselves, so the two move together; on Windows a payload on another drive
    /// (--write-launcher) has no relative path, and the launchers name its full path instead of appending it to their own
    /// directory (review 1.37, TC-26).
    /// </summary>
    [Fact]
    public void LaunchersNameAPayloadOnAnotherDriveByItsPath()
    {
        string directory = Directory.CreateTempSubdirectory("llvmnet-unit-").FullName;
        try
        {
            string output = Path.Combine(directory, "tool");
            string drive = Path.GetPathRoot(directory)!.StartsWith('Z') ? "Y" : "Z";
            string payload = OperatingSystem.IsWindows() ? drive + @":\tools\tool.dll" : Path.Combine(directory, "payload", "tool.dll");
            Toolchain.Launcher(output, payload, windows: true);
            string script = File.ReadAllText(output), batch = File.ReadAllText(output + ".cmd");
            if (OperatingSystem.IsWindows())
            {
                Assert.Contains($" '{drive}:/tools/tool.dll' \"$@\"", script);
                Assert.Contains($"dotnet \"{drive}:\\tools\\tool.dll\" %*", batch);
            }
            else
            {
                Assert.Contains(" \"$root\"/'payload/tool.dll' \"$@\"", script);
                Assert.Contains("dotnet \"%~dp0payload\\tool.dll\" %*", batch);
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>A bare tool name is found on PATH, so it is never the toolchain's own tool, even when the current directory
    /// is the toolchain's tool directory (review 1.26, TC-26).</summary>
    [Fact]
    public void BareToolNamesAreNotInTheCurrentDirectory()
    {
        Assert.False(Toolchain.InDirectory("dotnet", Environment.CurrentDirectory));
        Assert.True(Toolchain.InDirectory(Path.Combine(Environment.CurrentDirectory, "dotnet"), Environment.CurrentDirectory));
    }

    /// <summary>
    /// A tool that writes more than a pipe holds to standard output while llvmnet reads its standard error (crossgen2 names
    /// every file it writes) finishes instead of blocking both processes (review 1.16, TC-26).
    /// </summary>
    [Fact]
    public async Task CaptureReadsBothStreamsTogether()
    {
        if (OperatingSystem.IsWindows()) return;
        var capture = Task.Run(() => Toolchain.Capture("/bin/sh", ["-c", "head -c 1048576 /dev/zero | tr '\\0' x; echo done >&2"], false, null, out int status) is string text && status == 0 ? text : null);
        Assert.Same(capture, await Task.WhenAny(capture, Task.Delay(TimeSpan.FromSeconds(60))));
        string? output = await capture;
        Assert.Equal(1048576 + "done\n".Length, output?.Length);
        Assert.EndsWith("xdone\n", output);
    }

    /// <summary>
    /// NativeAOT projects drop ICU on Linux and macOS but keep it for win-* runtime identifiers, where .NET needs it to
    /// resolve IANA time-zone names (PF-10); `dotnet msbuild -getProperty` evaluates the condition the same way.
    /// </summary>
    [Fact]
    public void NativeAotProjectsKeepIcuOnWindows()
    {
        string directory = Directory.CreateTempSubdirectory("llvmnet-unit-").FullName;
        try
        {
            string assembly = Path.Combine(directory, "input", "program.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(assembly)!);
            File.Copy(typeof(Toolchain).Assembly.Location, assembly);   // any managed assembly: the project names it
            string project = Path.Combine(directory, "project");
            Directory.CreateDirectory(project);
            Toolchain.AotProject(assembly, project, "Speed", "", false, []);
            XElement setting = XDocument.Load(Path.Combine(project, "NativeHost.csproj")).Descendants("InvariantGlobalization").Single();
            Assert.Equal("true", setting.Value);
            Assert.Equal("!$(RuntimeIdentifier.StartsWith('win'))", setting.Attribute("Condition")?.Value);
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>
    /// File and library names in the NativeAOT project are MSBuild-escaped, so that MSBuild reads them as written: a
    /// reference named l;ib$(Configuration) is one item, not two with a property expanded (review 2.2, TC-26).
    /// </summary>
    [Fact]
    public void NativeAotProjectNamesAreReadLiterally()
    {
        string directory = Directory.CreateTempSubdirectory("llvmnet-unit-").FullName;
        try
        {
            string input = Directory.CreateDirectory(Path.Combine(directory, "input")).FullName;
            string assembly = Path.Combine(input, "program.dll");
            File.Copy(typeof(Toolchain).Assembly.Location, assembly);
            File.Copy(typeof(Toolchain).Assembly.Location, Path.Combine(input, "l;ib$(Configuration)%@'*.dll"));
            string project = Path.Combine(directory, "project");
            Toolchain.AotProject(assembly, project, "Speed", "", false, ["/opt/a;b(1).so", "libc$(x).so.6"]);
            XDocument document = XDocument.Load(Path.Combine(project, "NativeHost.csproj"));
            XElement reference = document.Descendants("Reference").Single();
            Assert.Equal("l%3Bib%24%28Configuration%29%25%40%27%2A", reference.Attribute("Include")?.Value);
            Assert.Equal("$(MSBuildThisFileDirectory)l%3Bib%24%28Configuration%29%25%40%27%2A.dll", reference.Element("HintPath")?.Value);
            Assert.True(File.Exists(Path.Combine(project, "l;ib$(Configuration)%@'*.dll")));
            Assert.Equal("/opt/a%3Bb%281%29.so", document.Descendants("NativeLibrary").Single().Attribute("Include")?.Value);
            Assert.Equal("-l:libc%24%28x%29.so.6", document.Descendants("LinkerArg").Single().Attribute("Include")?.Value);
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>A pack the restore found in a NuGet fallback folder is taken from there, not looked for in the global
    /// packages folder, which project.assets.json lists first (review 1.34, TC-26).</summary>
    [Fact]
    public void RestoredPacksAreFoundInEveryPackagesFolder()
    {
        string directory = Directory.CreateTempSubdirectory("llvmnet-unit-").FullName;
        try
        {
            string global = Directory.CreateDirectory(Path.Combine(directory, "global")).FullName;
            string fallback = Directory.CreateDirectory(Path.Combine(directory, "fallback")).FullName;
            string pack = Directory.CreateDirectory(Path.Combine(fallback, "microsoft.netcore.app.crossgen2.linux-x64", "10.0.15")).FullName;
            string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["packageFolders"] = new Dictionary<string, object> { [global + Path.DirectorySeparatorChar] = new(), [fallback + Path.DirectorySeparatorChar] = new() },
                ["project"] = new { frameworks = new Dictionary<string, object> { ["net10.0"] = new { downloadDependencies = new[] { new { name = "Microsoft.NETCore.App.Crossgen2.linux-x64", version = "[10.0.15, 10.0.15]" } } } } },
            });
            using var assets = System.Text.Json.JsonDocument.Parse(json);
            Assert.Equal(Path.GetFullPath(pack), Path.GetFullPath(Toolchain.RestoredPack(assets.RootElement, "Microsoft.NETCore.App.Crossgen2.linux-x64")!));
            Assert.Null(Toolchain.RestoredPack(assets.RootElement, "Microsoft.NETCore.App.Runtime.linux-x64"));
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>`--aot-instruction-set x86-64-v3` (PF-08) becomes ILC's x86-64-v3 level for x64 targets only.</summary>
    [Fact]
    public void X86V3AppliesToX64Targets()
    {
        string directory = Directory.CreateTempSubdirectory("llvmnet-unit-").FullName;
        try
        {
            string assembly = Path.Combine(directory, "input", "program.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(assembly)!);
            File.Copy(typeof(Toolchain).Assembly.Location, assembly);
            string project = Path.Combine(directory, "project");
            Directory.CreateDirectory(project);
            Toolchain.AotProject(assembly, project, "Speed", "x86-64-v3", false, []);
            XElement setting = XDocument.Load(Path.Combine(project, "NativeHost.csproj")).Descendants("IlcInstructionSet").Single();
            Assert.Equal("x86-64-v3", setting.Value);
            Assert.Equal("$(RuntimeIdentifier.EndsWith('-x64'))", setting.Attribute("Condition")?.Value);
            Assert.Throws<ArgumentException>(() => Toolchain.NativeAot(assembly, Path.Combine(directory, "out"), directory, "linux-arm64", "Speed", "x86-64-v3", false, false, []));
        }
        finally { Directory.Delete(directory, true); }
    }
}
