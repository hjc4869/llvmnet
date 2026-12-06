namespace LlvmNet.UnitTests;

/// <summary>
/// The class of each export of a library with more exports than Program holds is part of the library's public surface
/// (BE-50): the first byte of the SHA-256 of the name's UTF-8 bytes, so these names keep these classes in every
/// compiler version. tests/many-functions.sh checks the same rule against whole libraries.
/// </summary>
public sealed class ExportClassesTests
{
    [Theory]
    [InlineData("f61", "Program")]
    [InlineData("f0", "Program86")]
    [InlineData("main", "Program0D")]
    [InlineData("LLVMBuildAdd", "ProgramE9")]
    [InlineData("_ZN4llvm11LLVMContextC1Ev", "Program9C")]
    [InlineData("naïve", "ProgramF8")]
    public void ClassOfAnExportDependsOnItsNameAlone(string name, string expected) =>
        Assert.Equal(expected, CilCompiler.ExportClassName(CilCompiler.ExportClassIndex(name)));
}
