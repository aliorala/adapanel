using System.Text;

namespace AdaPanel.Infrastructure.Database;

/// <summary>
/// Streams a SQL dump and lists every database it can write to: <c>USE</c>, <c>CREATE/DROP/ALTER
/// DATABASE</c> and database-qualified object names (<c>db.table</c>). Strings, quoted identifiers,
/// comments and version-conditional comments (<c>/*! ... */</c>, which the server DOES execute) are
/// handled. Anything that cannot be scoped safely (unterminated string/comment, client commands such as
/// <c>source</c>/<c>\.</c>, <c>PREPARE</c>/<c>EXECUTE</c>, NO_BACKSLASH_ESCAPES or ANSI_QUOTES) yields
/// <see cref="Result.Unknown"/>: the caller must then lock the whole engine.
/// </summary>
internal static class MySqlDumpScope
{
    internal sealed record Result(IReadOnlyCollection<string> Databases, bool Unknown);

    // Keywords after which "name.object" names a database.
    private static readonly HashSet<string> QualifierKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INTO", "TABLE", "TABLES", "VIEW", "TRIGGER", "PROCEDURE", "FUNCTION", "EVENT", "ON", "UPDATE", "REFERENCES",
        "FROM", "JOIN", "TRUNCATE", "EXISTS", "TO", "CALL", "LIKE", "IGNORE", "ALTER", "DESCRIBE", "INSERT", "REPLACE"
    };

    private static readonly HashSet<string> ListStatements = new(StringComparer.OrdinalIgnoreCase) { "LOCK", "DROP", "RENAME" };

    private const string SandboxHeaderRest = "\\- enable the sandbox mode */";

    private readonly record struct Token(char Kind, string Text); // W word, Q quoted identifier, S string, Y symbol

    internal static async Task<Result> ScanAsync(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, new UTF8Encoding(false), true, 1 << 16);
        return await ScanAsync(reader, cancellationToken);
    }

    internal static Result Scan(string sql)
    {
        return ScanCore(new Source(sql.AsMemory()), CancellationToken.None);
    }

    internal static async Task<Result> ScanAsync(TextReader reader, CancellationToken cancellationToken)
    {
        // Dumps are scanned in one pass; the text is read in chunks to keep memory bounded.
        return await Task.Run(() => ScanCore(new Source(reader), cancellationToken), cancellationToken);
    }

    private sealed class Source
    {
        private readonly TextReader? reader;
        private readonly char[] buffer = new char[1 << 16];
        private int length, position;
        private readonly ReadOnlyMemory<char> whole;
        private bool wholeMode;

        internal Source(TextReader reader) { this.reader = reader; }
        internal Source(ReadOnlyMemory<char> text) { whole = text; wholeMode = true; length = text.Length; }

        private bool Fill()
        {
            if (wholeMode || reader is null) return false;
            // Keep unread chars (lookahead of up to 3) when refilling.
            var keep = length - position;
            Array.Copy(buffer, position, buffer, 0, keep);
            position = 0;
            length = keep;
            var read = reader.Read(buffer, length, buffer.Length - length);
            length += read;
            return read > 0;
        }

        private char At(int offset)
        {
            while (position + offset >= length)
            {
                if (!Fill()) return '\0';
            }

            return wholeMode ? whole.Span[position + offset] : buffer[position + offset];
        }

        internal bool Eof => At(0) == '\0' && position >= length;
        internal char Peek(int offset = 0) => At(offset);
        internal bool StartsWith(string text)
        {
            for (var i = 0; i < text.Length; i++) if (At(i) != text[i]) return false;
            return true;
        }
        internal char Read() { var c = At(0); position++; return c; }
        internal void Skip(int count) { for (var i = 0; i < count; i++) Read(); }
    }

    private static Result ScanCore(Source source, CancellationToken ct)
    {
        var databases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unknown = false;
        var conditionalDepth = 0;
        Token? prev = null, prev2 = null;
        string statementFirst = string.Empty;
        var expectDatabaseName = false;
        var steps = 0;

        string? pendingOn = null;
        var pendingOnStage = 0;

        void Push(Token token)
        {
            if (pendingOnStage == 2)
            {
                // Comparison/arithmetic after the object means "alias.column": not a database. Anything else is kept (safe side).
                var isOperator = token is { Kind: 'Y' } y && "=<>!+-*/%&|^)".Contains(y.Text[0])
                    || token is { Kind: 'W' } w && w.Text.ToUpperInvariant() is "AND" or "OR" or "IN" or "IS" or "LIKE" or "BETWEEN" or "NOT" or "WHERE" or "ORDER" or "GROUP" or "LEFT" or "RIGHT" or "INNER" or "JOIN" or "LIMIT";
                if (!isOperator && pendingOn is not null) databases.Add(pendingOn);
                pendingOn = null;
                pendingOnStage = 0;
            }
            else if (pendingOnStage == 1)
            {
                pendingOnStage = token is { Kind: 'Y', Text: "." } ? 1 : 2; // skip the dot itself
            }

            prev2 = prev;
            prev = token;
        }

        while (!source.Eof && !unknown)
        {
            if ((++steps & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            var c = source.Peek();
            if (char.IsWhiteSpace(c)) { source.Read(); continue; }

            if (c == '#') { SkipLine(source); continue; }
            if (c == '-' && source.Peek(1) == '-' && (source.Peek(2) == '\0' || char.IsWhiteSpace(source.Peek(2)) || char.IsControl(source.Peek(2))))
            {
                SkipLine(source);
                continue;
            }

            if (c == '/' && source.Peek(1) == '*')
            {
                var executable = source.Peek(2) == '!' || (source.Peek(2) == 'M' && source.Peek(3) == '!');
                if (executable)
                {
                    source.Skip(source.Peek(2) == '!' ? 3 : 4);
                    while (char.IsDigit(source.Peek())) source.Read();
                    // mysqldump 11.x writes this exact first line; it only enables the sandbox mode.
                    // Anything else starting with a backslash stays a client command (Unknown).
                    if (source.StartsWith(SandboxHeaderRest)) { source.Skip(SandboxHeaderRest.Length); continue; }
                    conditionalDepth++;
                    continue;
                }

                source.Skip(2);
                if (!SkipBlockComment(source)) unknown = true;
                continue;
            }

            if (c == '*' && source.Peek(1) == '/' && conditionalDepth > 0)
            {
                source.Skip(2);
                conditionalDepth--;
                continue;
            }

            if (c is '\'' or '"')
            {
                var text = ReadString(source, c, out var terminated);
                if (!terminated) { unknown = true; continue; }
                // Only a SET statement can change the escaping/quoting rules; the same words inside row data are just data.
                if (statementFirst.Equals("SET", StringComparison.OrdinalIgnoreCase))
                {
                    var upper = text.ToUpperInvariant();
                    if (upper.Contains("NO_BACKSLASH_ESCAPES", StringComparison.Ordinal) || upper.Contains("ANSI_QUOTES", StringComparison.Ordinal) || upper.Contains("ANSI", StringComparison.Ordinal))
                    {
                        unknown = true; // string escaping rules change: the rest cannot be scanned reliably.
                    }
                }

                Push(new Token('S', text));
                continue;
            }

            if (c == '`')
            {
                source.Read();
                var name = ReadBacktick(source, out var terminated);
                if (!terminated) { unknown = true; continue; }
                HandleName(new Token('Q', name));
                continue;
            }

            if (c == '\\')
            {
                source.Read();
                // A backslash outside a string is a mysql client command (\u, \., \r ...).
                unknown = true;
                continue;
            }

            if (IsWordChar(c))
            {
                var sb = new StringBuilder();
                // An unquoted 0x... blob can be gigabytes long: only the first chars matter for names/keywords.
                while (IsWordChar(source.Peek())) { var ch = source.Read(); if (sb.Length < 256) sb.Append(ch); }
                var word = sb.ToString();
                if (word.Equals("DELIMITER", StringComparison.OrdinalIgnoreCase) && prev is null or { Kind: 'Y', Text: ";" } or { Kind: 'Y', Text: "/" } or { Kind: 'Y', Text: "$" } or { Kind: 'Y', Text: "|" })
                {
                    // The rest of the line is the new delimiter, whatever it is. The next line starts a statement.
                    SkipLine(source);
                    statementFirst = string.Empty;
                    expectDatabaseName = false;
                    Push(new Token('Y', ";"));
                    continue;
                }

                if (prev is null or { Kind: 'Y', Text: ";" } or { Kind: 'Y', Text: "/" } or { Kind: 'Y', Text: "$" })
                {
                    if (word.Equals("SOURCE", StringComparison.OrdinalIgnoreCase) || word.Equals("CONNECT", StringComparison.OrdinalIgnoreCase)
                        || word.Equals("PREPARE", StringComparison.OrdinalIgnoreCase) || word.Equals("EXECUTE", StringComparison.OrdinalIgnoreCase))
                    {
                        unknown = true;
                        continue;
                    }
                }

                HandleName(new Token('W', word));
                continue;
            }

            source.Read();
            if (c == '.')
            {
                // name.object: P is the token before '.', K the one before P.
                var next = source.Peek();
                var nextIsName = IsWordChar(next) || next == '`' || next == '*';
                if (nextIsName && prev is { Kind: 'W' or 'Q' } p && !(p.Kind == 'W' && p.Text.All(char.IsDigit)))
                {
                    var qualifierFollows = prev2 is { Kind: 'W' } k && QualifierKeywords.Contains(k.Text);
                    var listFollows = prev2 is { Kind: 'Y', Text: "," } && ListStatements.Contains(statementFirst);
                    if (qualifierFollows && prev2 is { Kind: 'W' } on && on.Text.Equals("ON", StringComparison.OrdinalIgnoreCase))
                    {
                        // "ON a.id = b.id" (join/trigger condition) vs "ON db.table": decided by what follows the object.
                        pendingOn = p.Text;
                        pendingOnStage = 1;
                    }
                    else if (qualifierFollows || listFollows)
                    {
                        databases.Add(p.Text);
                    }
                }
            }

            if (c == ';') { statementFirst = string.Empty; expectDatabaseName = false; }
            Push(new Token('Y', c.ToString()));
        }

        if (pendingOn is not null && pendingOnStage > 0) databases.Add(pendingOn);
        return new Result(unknown ? [] : [.. databases], unknown);

        void HandleName(Token token)
        {
            if (statementFirst.Length == 0 && token.Kind == 'W') statementFirst = token.Text;
            if (token.Kind == 'W')
            {
                var upper = token.Text.ToUpperInvariant();
                if (upper is "DATABASE" or "SCHEMA" && prev is { Kind: 'W' } before
                    && before.Text.ToUpperInvariant() is "CREATE" or "DROP" or "ALTER" or "REPLACE")
                {
                    expectDatabaseName = true;
                    Push(token);
                    return;
                }

                if (expectDatabaseName && upper is "IF" or "NOT" or "EXISTS")
                {
                    Push(token);
                    return;
                }
            }

            if (expectDatabaseName)
            {
                databases.Add(token.Text);
                expectDatabaseName = false;
            }
            else if (prev is { Kind: 'W' } useWord && useWord.Text.Equals("USE", StringComparison.OrdinalIgnoreCase)
                && !(token.Kind == 'W' && token.Text.ToUpperInvariant() is "INDEX" or "KEY" or "FOR" or "ORDER" or "GROUP" or "JOIN"))
            {
                databases.Add(token.Text);
            }

            Push(token);
        }
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' || c > 127;

    private static void SkipLine(Source source)
    {
        while (!source.Eof && source.Peek() != '\n') source.Read();
    }

    private static bool SkipBlockComment(Source source)
    {
        while (!source.Eof)
        {
            if (source.Peek() == '*' && source.Peek(1) == '/') { source.Skip(2); return true; }
            source.Read();
        }

        return false;
    }

    private static string ReadString(Source source, char quote, out bool terminated)
    {
        source.Read();
        var sb = new StringBuilder();
        while (!source.Eof)
        {
            var c = source.Read();
            if (c == '\\') { if (sb.Length < 256) sb.Append(c); source.Read(); continue; }
            if (c == quote)
            {
                if (source.Peek() == quote) { source.Read(); continue; }
                terminated = true;
                return sb.ToString();
            }

            if (sb.Length < 256) sb.Append(c);
        }

        terminated = false;
        return sb.ToString();
    }

    private static string ReadBacktick(Source source, out bool terminated)
    {
        var sb = new StringBuilder();
        while (!source.Eof)
        {
            var c = source.Read();
            if (c == '`')
            {
                if (source.Peek() == '`') { source.Read(); sb.Append('`'); continue; }
                terminated = true;
                return sb.ToString();
            }

            sb.Append(c);
        }

        terminated = false;
        return sb.ToString();
    }
}
