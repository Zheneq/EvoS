using Xunit.Sdk;

namespace Tests.Architecture;

public class RatchetTest
{
    [Fact]
    public void PassesWhenTheListMatches()
    {
        Ratchet.Check(["b", "a", "a"], ["a", "b"]);
    }

    [Fact]
    public void ListsEveryDifference()
    {
        string expected = string.Join(Environment.NewLine,
            "New violations (fix them, or add them to the allowlist with a reason in the review):",
            "  new",
            "No longer violations (remove them from the allowlist):",
            "  gone",
            "  twice",
            "On the allowlist more than once:",
            "  twice");

        XunitException exception = Assert.Throws<XunitException>(
            () => Ratchet.Check(["kept", "new"], ["kept", "twice", "gone", "twice"]));

        Assert.Equal(expected, exception.Message);
    }
}
