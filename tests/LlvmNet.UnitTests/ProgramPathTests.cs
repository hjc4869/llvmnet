namespace LlvmNet.UnitTests;

/// <summary>
/// The paths the compiler gives the llvmnet-built LLVM on Windows (LlvmManaged.ProgramPath, docs/dev/host-abi.md): a drive
/// is a root directory named by its letter, and a path relative to a drive's current directory is resolved first
/// (review 1.26), here as if C:'s current directory were C:\work and D:'s were D:\other.
/// </summary>
public sealed class ProgramPathTests
{
    private static string FullPath(string path) => path switch
    {
        "C:foo.c" => @"C:\work\foo.c",
        "C:" => @"C:\work",
        "d:sub\\x.bc" => @"D:\other\sub\x.bc",
        _ => throw new ArgumentException($"unexpected path {path}")
    };

    [Theory]
    [InlineData(@"C:\x\y.bc", "/c/x/y.bc")]
    [InlineData("C:/x/y.bc", "/c/x/y.bc")]
    [InlineData(@"C:\", "/c/")]
    [InlineData("C:foo.c", "/c/work/foo.c")]
    [InlineData("C:", "/c/work")]
    [InlineData(@"d:sub\x.bc", "/d/other/sub/x.bc")]
    [InlineData(@"\\server\share\x.bc", "//server/share/x.bc")]
    [InlineData(@"\rooted\x.bc", "/rooted/x.bc")]
    [InlineData(@"sub\x.bc", "sub/x.bc")]
    [InlineData("", "")]
    public void WindowsPathsBecomeProgramPaths(string host, string program) =>
        Assert.Equal(program, LlvmManaged.WindowsProgramPath(host, FullPath));
}
