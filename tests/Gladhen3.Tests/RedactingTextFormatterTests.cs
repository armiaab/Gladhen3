using System;
using System.IO;
using System.Linq;
using Gladhen3.Services;
using Serilog.Events;
using Serilog.Formatting.Display;
using Serilog.Parsing;
using Xunit;

namespace Gladhen3.Tests;

/// <summary>Log lines name files, not the Windows account they sit under.</summary>
public sealed class RedactingTextFormatterTests
{
    private const string Profile = @"C:\Users\ann";

    private static string Render(string? profile, string path, Exception? exception = null)
    {
        var template = new MessageTemplateParser().Parse("Saved {Path}");
        var logEvent = new LogEvent(
            DateTimeOffset.Now, LogEventLevel.Information, exception, template,
            [new LogEventProperty("Path", new ScalarValue(path))]);

        var formatter = new RedactingTextFormatter(new MessageTemplateTextFormatter("{Message:lj}{NewLine}{Exception}"), profile);
        using var output = new StringWriter();
        formatter.Format(logEvent, output);
        return output.ToString();
    }

    [Theory]
    [InlineData(@"C:\Users\ann\Documents\a.pdf", @"%USERPROFILE%\Documents\a.pdf")]
    [InlineData(@"c:\users\ANN\Documents\a.pdf", @"%USERPROFILE%\Documents\a.pdf")]
    [InlineData(@"C:\Users\ann", @"%USERPROFILE%")]
    public void ReplacesTheProfileFolder(string path, string expected)
    {
        Assert.Equal("Saved " + expected, Render(Profile, path).TrimEnd());
    }

    /// <summary>Another account whose name starts the same way is left alone.</summary>
    [Fact]
    public void LeavesALongerNameAlone()
    {
        Assert.Equal(@"Saved C:\Users\anna\a.pdf", Render(Profile, @"C:\Users\anna\a.pdf").TrimEnd());
    }

    [Fact]
    public void RedactsExceptionText()
    {
        var exception = new IOException(@"Access to the path 'C:\Users\ann\a.pdf' is denied.");

        var text = Render(Profile, @"D:\b.pdf", exception);

        Assert.Contains(@"'%USERPROFILE%\a.pdf'", text, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\ann\", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TrailingSeparatorOnTheProfileMakesNoDifference()
    {
        Assert.Equal(@"Saved %USERPROFILE%\a.pdf", Render(Profile + @"\", @"C:\Users\ann\a.pdf").TrimEnd());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NoProfileChangesNothing(string? profile)
    {
        Assert.Equal(@"Saved C:\Users\ann\a.pdf", Render(profile, @"C:\Users\ann\a.pdf").TrimEnd());
    }

    [Fact]
    public void RedactsEveryOccurrence()
    {
        var text = Render(Profile, @"C:\Users\ann\a.pdf", new IOException(@"C:\Users\ann\x and C:\Users\ann\y"));

        Assert.Equal(3, text.Split("%USERPROFILE%").Length - 1);
        Assert.DoesNotContain(Profile, text.Split('\n').First(), StringComparison.OrdinalIgnoreCase);
    }
}
