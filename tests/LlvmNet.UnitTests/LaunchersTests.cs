using LlvmNet.Runtime;

namespace LlvmNet.UnitTests;

public sealed class LaunchersTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("llvmnet-launchers-").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private static string RealPath(string path) => Path.GetFullPath(path);

    [Fact]
    public void ResolveFollowsLinkedParentDirectories()
    {
        // Review 1.66: /proc/self/exe names the file with every link resolved, those of its directories too (macOS's
        // /tmp -> /private/tmp, a linked bin directory).
        if (OperatingSystem.IsWindows()) return;
        string real = Directory.CreateDirectory(Path.Combine(directory, "real", "bin")).FullName;
        File.WriteAllText(Path.Combine(real, "prog"), "");
        Directory.CreateSymbolicLink(Path.Combine(directory, "linked"), "real");
        File.CreateSymbolicLink(Path.Combine(real, "alias"), "../bin/prog");
        Directory.CreateDirectory(Path.Combine(directory, "other"));
        Directory.CreateSymbolicLink(Path.Combine(directory, "other", "up"), Path.Combine(real));
        string expected = Path.Combine(Launchers.Resolve(directory), "real", "bin", "prog");
        Assert.Equal(expected, Launchers.Resolve(Path.Combine(directory, "linked", "bin", "prog")));
        Assert.Equal(expected, Launchers.Resolve(Path.Combine(directory, "linked", "bin", "alias")));
        // The kernel resolves "up" before "..": up/.. is real, not other.
        Assert.Equal(expected, Launchers.Resolve(Path.Combine(directory, "other", "up", "..", "bin", "prog")));
        Assert.Equal(expected, Launchers.Resolve(expected));
    }

    [Fact]
    public void ResolveDoesNotFollowALinkLoopForever()
    {
        if (OperatingSystem.IsWindows()) return;
        File.CreateSymbolicLink(Path.Combine(directory, "loop"), "loop");
        Assert.ThrowsAny<IOException>(() => Launchers.Resolve(Path.Combine(directory, "loop")));
        Assert.Null(Launchers.Payload(Path.Combine(directory, "loop")));
    }

    [Fact]
    public void PayloadReadsALongSecondLine()
    {
        // Review 1.66: the payload's path on the launcher's second line may be longer than the 1 KB that was read.
        // The "./" steps make the line long while the path stays inside macOS's 1024-byte PATH_MAX.
        string nested = Directory.CreateDirectory(Path.Combine(directory, new string('a', 200) + "é")).FullName;
        string payload = Path.Combine(nested, "program.dll");
        File.WriteAllText(payload, "");
        string launcher = Path.Combine(directory, "prog");
        string relative = string.Concat(Enumerable.Repeat("./", 450)) + Path.GetRelativePath(directory, payload).Replace('\\', '/');
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(relative) > 1100);
        File.WriteAllText(launcher, $"#!/bin/sh\n# {Launchers.Marker}{relative}\nexec dotnet \"$0\"\n");
        Assert.Equal(RealPath(Path.Combine(Launchers.Resolve(directory), Path.GetRelativePath(directory, payload))), Launchers.Payload(launcher));
    }
}
