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
        }
        finally { Directory.Delete(directory, true); }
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
