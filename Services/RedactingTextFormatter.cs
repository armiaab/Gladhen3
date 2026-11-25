using System;
using System.IO;
using System.Text.RegularExpressions;
using Serilog.Events;
using Serilog.Formatting;

namespace Gladhen3.Services;

/// <summary>Writes log events with the user's profile folder replaced by <c>%USERPROFILE%</c>.</summary>
/// <remarks>
/// Paths name the Windows account (C:\Users\name\...), and logs get attached to bug reports.
/// The rest of each path stays, since that is what makes a log useful. Applied to the rendered
/// line, so exception text is covered as well as message properties.
/// </remarks>
internal sealed class RedactingTextFormatter : ITextFormatter
{
    public const string Placeholder = "%USERPROFILE%";

    private readonly ITextFormatter _inner;
    private readonly Regex? _profile;

    /// <param name="profileDirectory">The folder to hide; nothing is replaced if it is empty.</param>
    public RedactingTextFormatter(ITextFormatter inner, string? profileDirectory)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;

        var profile = profileDirectory?.TrimEnd('\\', '/');
        if (!string.IsNullOrEmpty(profile))
        {
            // Only the whole folder name: C:\Users\ann must not turn C:\Users\anna into %USERPROFILE%a.
            _profile = new Regex(
                Regex.Escape(profile) + @"(?=[\\/\s""',;:)\]}]|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline,
                TimeSpan.FromSeconds(1));
        }
    }

    public void Format(LogEvent logEvent, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(output);

        if (_profile == null)
        {
            _inner.Format(logEvent, output);
            return;
        }

        using var buffer = new StringWriter(output.FormatProvider);
        _inner.Format(logEvent, buffer);
        output.Write(_profile.Replace(buffer.ToString(), Placeholder));
    }
}
