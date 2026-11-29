using System.Text.RegularExpressions;

namespace RelayLink.Protocol;

public sealed partial class RelayLinkSemVer : IComparable<RelayLinkSemVer>
{
    private readonly string[] numbers;
    private readonly string[] prerelease;

    private RelayLinkSemVer(string version, string[] numbers, string[] prerelease)
    {
        Version = version;
        this.numbers = numbers;
        this.prerelease = prerelease;
    }

    public string Version { get; }
    public bool IsPrerelease => prerelease.Length > 0;

    public static RelayLinkSemVer? Parse(string? value)
    {
        if (value is null || value.Length > 256) return null;
        var match = Pattern().Match(value);
        if (!match.Success) return null;
        var identifiers = match.Groups[2].Value.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (identifiers.Any(part => IsNumeric(part) && part.Length > 1 && part[0] == '0')) return null;
        var core = match.Groups[1].Value;
        return new RelayLinkSemVer(identifiers.Length == 0 ? core : core + "-" + match.Groups[2].Value, core.Split('.'), identifiers);
    }

    public int CompareTo(RelayLinkSemVer? other)
    {
        if (other is null) return 1;

        for (var i = 0; i < numbers.Length; i++)
        {
            var comparison = CompareNumeric(numbers[i], other.numbers[i]);
            if (comparison != 0) return comparison;
        }

        if (IsPrerelease != other.IsPrerelease) return other.IsPrerelease.CompareTo(IsPrerelease);
        for (var i = 0; i < Math.Min(prerelease.Length, other.prerelease.Length); i++)
        {
            var left = prerelease[i];
            var right = other.prerelease[i];
            var leftNumeric = IsNumeric(left);
            var rightNumeric = IsNumeric(right);
            var comparison = leftNumeric && rightNumeric ? CompareNumeric(left, right)
                : leftNumeric != rightNumeric ? rightNumeric.CompareTo(leftNumeric) : string.CompareOrdinal(left, right);
            if (comparison != 0) return comparison;
        }
        return prerelease.Length.CompareTo(other.prerelease.Length);
    }

    public override string ToString() => Version;

    private static bool IsNumeric(string value) => value.All(char.IsAsciiDigit);

    private static int CompareNumeric(string left, string right) =>
        left.Length == right.Length ? string.CompareOrdinal(left, right) : left.Length.CompareTo(right.Length);

    [GeneratedRegex(@"\Av?((?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
