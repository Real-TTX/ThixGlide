using ThixGlide.Core.Input;

namespace ThixGlide.Tests;

public sealed class LinuxKeyTests
{
    [Theory]
    [InlineData(0x04, 30)] // A
    [InlineData(0x28, 28)] // Enter
    [InlineData(0x29, 1)] // Escape
    [InlineData(0x4F, 106)] // right
    [InlineData(0xE0, 29)] // left Ctrl
    [InlineData(0xE3, 125)] // left Super
    [InlineData(0xE6, 100)] // AltGr
    [InlineData(0x64, 86)] // < > |
    public void Keys_go_to_the_codes_of_the_kernel_and_back(int usage, int code)
    {
        Assert.Equal(code, KeyMap.ToLinux((ushort)usage));
        Assert.Equal((ushort)usage, KeyMap.FromLinux(code));
    }

    [Fact]
    public void An_unknown_key_is_none()
    {
        Assert.Null(KeyMap.ToLinux(0xFFFF));
        Assert.Equal(0, KeyMap.FromLinux(0));
    }
}
