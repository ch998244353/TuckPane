using System.Text;

namespace TuckPane.Core;

internal static class StartupJobPolicy
{
    internal const string DetachedArgument = "--job-detached";
    internal const string NoDetachArgument = "--no-job-detach";
    internal const uint JobObjectLimitBreakawayOk = 0x00000800u;
    internal const uint JobObjectLimitSilentBreakawayOk = 0x00001000u;
    internal const uint JobObjectLimitKillOnJobClose = 0x00002000u;

    internal static bool HasKillOnJobClose(bool inJob, uint limitFlags) =>
        inJob && (limitFlags & JobObjectLimitKillOnJobClose) != 0;

    internal static bool CanBreakawayFromJob(uint limitFlags) =>
        (limitFlags & (JobObjectLimitBreakawayOk | JobObjectLimitSilentBreakawayOk)) != 0;

    internal static bool ShouldAttemptDetach(
        IReadOnlyList<string> args,
        string? testRoot,
        bool primaryAlreadyRunning,
        bool inJob,
        uint limitFlags)
    {
        if (!HasKillOnJobClose(inJob, limitFlags)) return false;
        if (!string.IsNullOrWhiteSpace(testRoot)) return false;
        if (primaryAlreadyRunning) return false;
        foreach (string arg in args)
        {
            if (arg.Equals(DetachedArgument, StringComparison.OrdinalIgnoreCase) ||
                arg.Equals(NoDetachArgument, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    internal static string[] StripInternalArguments(IReadOnlyList<string> args)
    {
        var result = new List<string>(args.Count);
        foreach (string arg in args)
        {
            if (arg.Equals(DetachedArgument, StringComparison.OrdinalIgnoreCase) ||
                arg.Equals(NoDetachArgument, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            result.Add(arg);
        }
        return result.ToArray();
    }

    internal static string BuildDetachedArgumentString(IReadOnlyList<string> args)
    {
        var parts = new List<string>(args.Count + 1);
        foreach (string arg in args)
        {
            if (arg.Equals(DetachedArgument, StringComparison.OrdinalIgnoreCase)) continue;
            parts.Add(QuoteWindowsArgument(arg));
        }
        parts.Add(DetachedArgument);
        return string.Join(' ', parts);
    }

    internal static string QuoteWindowsArgument(string argument)
    {
        if (string.IsNullOrEmpty(argument)) return "\"\"";
        bool needsQuotes = false;
        foreach (char ch in argument)
        {
            if (char.IsWhiteSpace(ch) || ch == '"')
            {
                needsQuotes = true;
                break;
            }
        }
        if (!needsQuotes) return argument;

        var builder = new StringBuilder(argument.Length + 4);
        builder.Append('"');
        int backslashes = 0;
        foreach (char ch in argument)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    builder.Append('\\', backslashes);
                    backslashes = 0;
                }
                builder.Append(ch);
            }
        }
        if (backslashes > 0) builder.Append('\\', backslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }
}
