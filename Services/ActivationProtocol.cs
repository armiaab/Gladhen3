using Serilog;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Gladhen3.Services;

/// <summary>
/// How files reach a running instance: a <c>gladhen2:</c> URI from the Explorer menu, or a
/// length-prefixed message from a second launch over a named pipe.
/// </summary>
internal static class ActivationProtocol
{
    /// <summary>Largest activation message accepted over the pipe.</summary>
    public const int MaxMessageBytes = 1024 * 1024;

    /// <summary>How long a connected sender has to deliver its message before it is dropped.</summary>
    public static readonly TimeSpan MessageTimeout = TimeSpan.FromSeconds(5);

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The pipe a second launch hands its files to.</summary>
    /// <remarks>
    /// Pipe names are machine-wide, but the single-instance mutex is per session. One fixed name
    /// let the first user's pipe block every other user's instance, so the name carries the
    /// user and the session, as the mutex effectively does.
    /// </remarks>
    public static string PipeName { get; } = CurrentPipeName();

    private static string CurrentPipeName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return $"Gladhen3_IPC_{identity.User!.Value}_{process.SessionId}";
    }

    /// <summary>The listening end: this user only, never over the network, one instance at a time.</summary>
    /// <remarks>
    /// The default DACL already keeps other users from writing, but says nothing about remote
    /// clients and lets anyone read; this one is explicit. One instance, because the listener
    /// handles one connection at a time and a squatter should not get a second.
    /// </remarks>
    public static NamedPipeServerStream CreateServer(string pipeName)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var owner = identity.Owner ?? user;

        var security = new PipeSecurity();
        security.SetOwner(owner);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        if (owner != user)
            security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));

        return NamedPipeServerStreamAcl.Create(
            pipeName, PipeDirection.In, maxNumberOfServerInstances: 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
            inBufferSize: 0, outBufferSize: 0, security);
    }

    /// <summary>The sending end, which refuses a pipe this user does not own.</summary>
    /// <remarks>CurrentUserOnly checks the server's owner, so a pipe squatted under this name never sees the paths.</remarks>
    public static NamedPipeClientStream CreateClient(string pipeName)
        => new(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);

    /// <summary>Reads one length-prefixed message, or null if it is malformed.</summary>
    /// <remarks>A pipe read can return a partial frame, so header and body are read exactly.</remarks>
    /// <exception cref="EndOfStreamException">The sender went away mid-message.</exception>
    public static async Task<List<string>?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken);

        var length = BitConverter.ToInt32(header, 0);

        // A launch with no files sends an empty message.
        if (length == 0) return [];

        if (length < 0 || length > MaxMessageBytes)
        {
            Log.Warning("Ignoring an activation message of {Length} bytes", length);
            return null;
        }

        var body = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            await stream.ReadExactlyAsync(body.AsMemory(0, length), cancellationToken);

            string message;
            try
            {
                message = StrictUtf8.GetString(body, 0, length);
            }
            catch (DecoderFallbackException)
            {
                Log.Warning("Ignoring an activation message that is not valid UTF-8");
                return null;
            }

            // '|' cannot appear in a Windows path, so it is a safe separator.
            return [.. message.Split('|', StringSplitOptions.RemoveEmptyEntries)];
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(body);
        }
    }

    /// <summary>Writes the message <see cref="ReadAsync"/> reads.</summary>
    /// <exception cref="ArgumentException">The paths do not fit in one message.</exception>
    public static void Write(Stream stream, IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(paths);

        var bytes = Encoding.UTF8.GetBytes(string.Join("|", paths));
        if (bytes.Length > MaxMessageBytes)
            throw new ArgumentException($"{paths.Count} paths make a {bytes.Length}-byte message; the limit is {MaxMessageBytes}.", nameof(paths));

        stream.Write(BitConverter.GetBytes(bytes.Length));
        stream.Write(bytes);
        stream.Flush();
    }

    /// <summary>The paths in the <c>files=</c> parameter of a raw (still escaped) query.</summary>
    /// <remarks>
    /// The shell extension encodes each path and joins them with bare commas, so split first
    /// and decode each part once. UnescapeDataString, not UrlDecode, which turns '+' into a space.
    /// </remarks>
    public static List<string> ParseFilesQuery(string rawQuery)
    {
        ArgumentNullException.ThrowIfNull(rawQuery);

        var paths = new List<string>();

        foreach (var pair in rawQuery.TrimStart('?').Split('&'))
        {
            if (!pair.StartsWith("files=", StringComparison.OrdinalIgnoreCase)) continue;

            foreach (var encoded in pair["files=".Length..].Split(','))
            {
                if (encoded.Length == 0) continue;

                var decoded = Uri.UnescapeDataString(encoded);
                if (decoded.Length > 0) paths.Add(decoded);
            }
        }

        return paths;
    }

    /// <summary>The scheme the package registers, and the one form the shell extension builds.</summary>
    public const string Scheme = "gladhen2";
    private const string OpenPath = "/open";

    /// <summary>The local paths in a <c>gladhen2:///open</c> activation URI; none if it is malformed.</summary>
    /// <remarks>
    /// Anything can invoke a registered protocol, a web page included, so bad input is expected,
    /// not exceptional. Network and device paths are dropped before anything touches them: even
    /// File.Exists on \\host\share connects to that host and offers the user's credentials.
    /// </remarks>
    public static List<string> ParseUri(string uriString)
    {
        if (!Uri.TryCreate(uriString, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Length != 0 ||
            !uri.AbsolutePath.Equals(OpenPath, StringComparison.OrdinalIgnoreCase))
        {
            Log.Warning("Ignoring a malformed activation URI");
            return [];
        }

        var paths = ParseFilesQuery(uri.GetComponents(UriComponents.Query, UriFormat.UriEscaped));
        var local = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            if (LocalPath(path) is { } full) local.Add(full);
        }

        if (local.Count != paths.Count)
            Log.Warning("Ignoring {Count} activation path(s) that are not on a local or mapped drive", paths.Count - local.Count);

        return local;
    }

    /// <summary>The normalised path if it names a file on a drive letter, otherwise null.</summary>
    /// <remarks>
    /// Rejects UNC (\\server\share, //server/share), device (\\?\, \\.\) and relative paths.
    /// Only string work happens here; nothing reaches the file system or the network. A mapped
    /// drive letter is accepted: the user mapped it, a link cannot.
    /// </remarks>
    public static string? LocalPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (path.Contains('\0') || !Path.IsPathFullyQualified(path)) return null;

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        var drive = full.Length >= 3 && char.IsAsciiLetter(full[0]) && full[1] == ':' && full[2] == '\\';
        return drive ? full : null;
    }
}
