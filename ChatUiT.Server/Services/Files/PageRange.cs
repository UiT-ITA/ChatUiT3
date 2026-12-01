using System.Globalization;

namespace ChatUiT.Server.Services.Files;

/// <summary>Pages or slides <see cref="First"/> to <see cref="Last"/>, counted from 1, both included.</summary>
public sealed record PageRange(int First, int Last)
{
    public bool Contains(int number) => number >= First && number <= Last;

    /// <summary>"5" or "2-7". Null when the text is not a range of positive numbers in order.</summary>
    public static PageRange? Parse(string? text)
    {
        var parts = (text ?? string.Empty).Split('-', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first) ||
            first < 1)
        {
            return null;
        }

        var last = first;
        if (parts.Length == 2 && (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out last) || last < first))
        {
            return null;
        }

        return new PageRange(first, last);
    }
}
