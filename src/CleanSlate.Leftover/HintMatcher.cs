namespace CleanSlate.Leftover;

/// <summary>Word-boundary matching so short hints such as "app" do not match every path or key.</summary>
internal static class HintMatcher
{
    public static bool IsWordMatch(string? text, string? hint)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(hint))
        {
            return false;
        }

        var h = hint.Trim();
        var index = 0;
        while (index <= text.Length - h.Length)
        {
            var found = text.IndexOf(h, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }

            var beforeOk = found == 0 || !IsWordChar(text[found - 1]);
            var afterIndex = found + h.Length;
            var afterOk = afterIndex >= text.Length || !IsWordChar(text[afterIndex]);
            if (beforeOk && afterOk)
            {
                return true;
            }

            index = found + 1;
        }

        return false;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c);
}