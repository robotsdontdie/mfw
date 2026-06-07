using Mfw.Core.Transport;

namespace Mfw.Cli;

/// <summary>
/// Per-user pipe names. The <see cref="Lock"/> pipe is a singleton claim
/// (max instances = 1) that gates the one host; the <see cref="Control"/> pipe is
/// the multi-instance connection endpoint clients dial. They must be separate
/// names because a named pipe's instance limit is fixed by its first instance —
/// claiming the control pipe with max=1 would cap it at a single concurrent client.
/// </summary>
public static class PipeNaming
{
    public static string Lock(string user) => $"mfw-{Sanitize(user)}-lock";

    public static string Control(string user) => PipeNames.Control(Sanitize(user));

    public static string CurrentUser => Sanitize(Environment.UserName);

    private static string Sanitize(string user)
    {
        var chars = user.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_');
        return new string(chars.ToArray());
    }
}
