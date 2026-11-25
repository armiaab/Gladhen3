using System;
using System.IO;
using Gladhen3.Services;
using Xunit;

namespace Gladhen3.Tests;

/// <summary>
/// How a codec DLL that cannot be used is reported, now that it is loaded with LoadLibraryEx
/// and a restricted dependency search rather than NativeLibrary.Load.
/// </summary>
public sealed class NativeCodecLoadTests
{
    private static readonly string System32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
    private static readonly string SysWow64 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);

    [Fact]
    public void MissingFileIsNotFound()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");

        var ex = Assert.Throws<CodecException>(() => NativeImageCodec.Load(path));

        Assert.Equal(CodecFailureReason.NotFound, ex.Reason);
    }

    [Fact]
    public void DllWithoutTheExportsIsNotACodec()
    {
        var ex = Assert.Throws<CodecException>(() => NativeImageCodec.Load(Path.Combine(System32, "version.dll")));

        Assert.Equal(CodecFailureReason.NotACodec, ex.Reason);
    }

    /// <summary>The test host is 64-bit, so SysWOW64 holds a DLL for the other architecture.</summary>
    [Fact]
    public void DllForAnotherArchitectureSaysSo()
    {
        Assert.True(Environment.Is64BitProcess);
        var x86 = Path.Combine(SysWow64, "version.dll");
        Assert.True(File.Exists(x86), $"{x86} is part of every 64-bit Windows");

        var ex = Assert.Throws<CodecException>(() => NativeImageCodec.Load(x86));

        Assert.Equal(CodecFailureReason.WrongArchitecture, ex.Reason);
    }

    [Fact]
    public void FileThatIsNotADllIsRefused()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        File.WriteAllText(path, "not a DLL");

        try
        {
            var ex = Assert.Throws<CodecException>(() => NativeImageCodec.Load(path));

            Assert.Equal(CodecFailureReason.WrongArchitecture, ex.Reason);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
