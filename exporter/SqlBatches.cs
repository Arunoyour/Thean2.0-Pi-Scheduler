using System.Text;

// Split only standalone GO delimiters outside SQL strings/comments/identifiers.
internal static class SqlBatches
{
    private static IEnumerable<string> Lines(TextReader reader)
    {
        var line = new StringBuilder(); var buffer = new char[8192]; int length;
        while ((length = reader.Read(buffer, 0, buffer.Length)) > 0)
            for (int i = 0; i < length; i++)
            {
                line.Append(buffer[i]);
                if (buffer[i] == '\n') { yield return line.ToString(); line.Clear(); }
            }
        if (line.Length > 0) yield return line.ToString();
    }
    public static IEnumerable<string> Read(TextReader reader)
    {
        var text = new StringBuilder(); char quote = '\0'; int comments = 0;
        foreach (var line in Lines(reader))
        {
            if (quote == '\0' && comments == 0 && line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                if (text.ToString().Trim().Length > 0) yield return text.ToString().Trim();
                text.Clear(); continue;
            }
            text.Append(line);
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i], next = i + 1 < line.Length ? line[i + 1] : '\0';
                if (comments > 0)
                {
                    if (c == '/' && next == '*') { comments++; i++; }
                    else if (c == '*' && next == '/') { comments--; i++; }
                    continue;
                }
                if (quote != '\0')
                {
                    if (c == quote) { if (next == quote) i++; else quote = '\0'; }
                    continue;
                }
                if (c == '-' && next == '-') break;
                if (c == '/' && next == '*') { comments++; i++; continue; }
                if (c is '\'' or '"') quote = c;
                else if (c == '[') quote = ']';
            }
        }
        if (quote != '\0' || comments != 0) throw new FormatException("Unterminated SQL token in export");
        if (text.ToString().Trim().Length > 0) yield return text.ToString().Trim();
    }
}
