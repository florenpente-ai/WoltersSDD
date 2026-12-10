using System.Text;

namespace FiscalDataPlatform.Application.Silver;

internal static class SilverCsvReader
{
    internal static IEnumerable<string[]> ReadRecords(string text, CancellationToken token)
    {
        var index = 0;
        while (index < text.Length)
        {
            token.ThrowIfCancellationRequested();
            var firstData = SkipHorizontalWhitespace(text, index);
            if (firstData == text.Length || IsNewline(text[firstData]))
            {
                index = SkipNewline(text, firstData);
                continue;
            }

            var fields = new List<string>();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var quote = SkipHorizontalWhitespace(text, index);
                if (quote < text.Length && text[quote] == '"')
                {
                    index = quote + 1;
                    fields.Add(ReadQuotedField(text, ref index, token));
                    index = SkipHorizontalWhitespace(text, index);
                    if (index < text.Length && text[index] != ',' && !IsNewline(text[index]))
                    {
                        throw new FormatException("Unexpected text after a quoted CSV field.");
                    }
                }
                else
                {
                    var end = text.AsSpan(index).IndexOfAny(',', '\r', '\n');
                    var length = end < 0 ? text.Length - index : end;
                    fields.Add(text.Substring(index, length));
                    index += length;
                }

                if (index == text.Length || text[index] != ',')
                {
                    break;
                }

                index++;
            }

            index = SkipNewline(text, index);
            yield return fields.ToArray();
        }
    }

    private static string ReadQuotedField(string text, ref int index, CancellationToken token)
    {
        var start = index;
        StringBuilder? unescaped = null;
        while (index < text.Length)
        {
            if ((index & 4095) == 0)
            {
                token.ThrowIfCancellationRequested();
            }

            if (text[index++] != '"')
            {
                continue;
            }

            var length = index - start - 1;
            if (index == text.Length || text[index] != '"')
            {
                return unescaped is null
                    ? text.Substring(start, length)
                    : unescaped.Append(text, start, length).ToString();
            }

            unescaped ??= new StringBuilder();
            unescaped.Append(text, start, length).Append('"');
            start = ++index;
        }

        throw new FormatException("Unclosed quoted CSV field.");
    }

    private static int SkipHorizontalWhitespace(string text, int index)
    {
        while (index < text.Length && !IsNewline(text[index]) && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        return index;
    }

    private static int SkipNewline(string text, int index)
    {
        if (index < text.Length && IsNewline(text[index]))
        {
            if (text[index++] == '\r' && index < text.Length && text[index] == '\n')
            {
                index++;
            }
        }

        return index;
    }

    private static bool IsNewline(char character) => character is '\r' or '\n';
}
