using Xunit.Sdk;

namespace Tests.Architecture;

/// <summary>
/// Compares the violations of a rule with the allowlist of today's ones. Fails on a violation the list does not
/// have (new debt) and on a listed one the code no longer has (the list shrinks with the code, so it never goes
/// stale).
/// </summary>
public static class Ratchet
{
    public static void Check(IEnumerable<string> found, IEnumerable<string> allowed)
    {
        string[] foundList = found.Distinct().Order(StringComparer.Ordinal).ToArray();
        string[] allowedList = allowed.ToArray();

        string[] listedTwice = allowedList
            .GroupBy(entry => entry)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
        string[] added = foundList.Except(allowedList).ToArray();
        string[] gone = allowedList.Except(foundList).Order(StringComparer.Ordinal).ToArray();

        List<string> message = [];
        AddSection(message, "New violations (fix them, or add them to the allowlist with a reason in the review):", added);
        AddSection(message, "No longer violations (remove them from the allowlist):", gone);
        AddSection(message, "On the allowlist more than once:", listedTwice);
        if (message.Count > 0)
        {
            throw new XunitException(string.Join(Environment.NewLine, message));
        }
    }

    private static void AddSection(List<string> message, string title, string[] entries)
    {
        if (entries.Length == 0)
        {
            return;
        }

        message.Add(title);
        message.AddRange(entries.Select(entry => "  " + entry));
    }
}
