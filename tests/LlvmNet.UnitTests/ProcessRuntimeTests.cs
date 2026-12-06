using LlvmNet.Runtime;

namespace LlvmNet.UnitTests;

public sealed class ProcessRuntimeTests
{
    [Fact]
    public void ProgramNameIsInTheProgramsPathForm()
    {
        // Review 1.67: started without a launcher (dotnet C:\...\program.dll, a NativeAOT program.exe), a Windows program
        // got argv[0] with the host's drive and backslashes while every other path it sees is /c/...
        Assert.Equal("/c/Users/me/bin/program.dll", ProcessRuntime.ProgramNameOf(null, @"C:\Users\me\bin\program.dll", windows: true));
        Assert.Equal("/c/Users/me/bin/tool", ProcessRuntime.ProgramNameOf(@"C:\Users\me\bin\tool", @"C:\x\program.dll", windows: true));
        Assert.Equal("program", ProcessRuntime.ProgramNameOf(null, null, windows: true));
        Assert.Equal("/home/me/bin/program.dll", ProcessRuntime.ProgramNameOf(null, "/home/me/bin/program.dll", windows: false));
        if (OperatingSystem.IsWindows()) Assert.DoesNotContain('\\', ProcessRuntime.ProgramName);
    }
}
