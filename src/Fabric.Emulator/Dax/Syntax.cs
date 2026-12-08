using System.Globalization;
using System.Text;

namespace Fabric.Emulator.Dax;

/// <summary>A DAX error. The message is what the caller sees, in Power BI's error shape.</summary>
public sealed class DaxException(string message) : Exception(message);

public enum TokenKind { Identifier, Quoted, Bracketed, Number, String, Operator, LParen, RParen, Comma, LBrace, RBrace, End }

public readonly record struct Token(TokenKind Kind, string Text, int Position)
{
    public bool Is(string keyword) => Kind == TokenKind.Identifier && Text.Equals(keyword, StringComparison.OrdinalIgnoreCase);
    public bool IsOp(string op) => Kind == TokenKind.Operator && Text == op;
}

public static class Lexer
{
    public static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/' || c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
                continue;
            }
            var start = i;
            switch (c)
            {
                case '(': tokens.Add(new(TokenKind.LParen, "(", i++)); continue;
                case ')': tokens.Add(new(TokenKind.RParen, ")", i++)); continue;
                case ',': tokens.Add(new(TokenKind.Comma, ",", i++)); continue;
                case '{': tokens.Add(new(TokenKind.LBrace, "{", i++)); continue;
                case '}': tokens.Add(new(TokenKind.RBrace, "}", i++)); continue;
                case '"':
                    tokens.Add(new(TokenKind.String, ReadDelimited(text, ref i, '"', '"'), start));
                    continue;
                case '\'':
                    tokens.Add(new(TokenKind.Quoted, ReadDelimited(text, ref i, '\'', '\''), start));
                    continue;
                case '[':
                    tokens.Add(new(TokenKind.Bracketed, ReadDelimited(text, ref i, '[', ']'), start));
                    continue;
            }
            if (char.IsDigit(c) || c == '.' && i + 1 < text.Length && char.IsDigit(text[i + 1]))
            {
                while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.')) i++;
                if (i < text.Length && (text[i] == 'e' || text[i] == 'E'))
                {
                    i++;
                    if (i < text.Length && (text[i] == '+' || text[i] == '-')) i++;
                    while (i < text.Length && char.IsDigit(text[i])) i++;
                }
                tokens.Add(new(TokenKind.Number, text[start..i], start));
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_' || text[i] == '.')) i++;
                tokens.Add(new(TokenKind.Identifier, text[start..i], start));
                continue;
            }
            var two = i + 1 < text.Length ? text.Substring(i, 2) : "";
            if (two is "<=" or ">=" or "<>" or "==" or "&&" or "||")
            {
                tokens.Add(new(TokenKind.Operator, two, i));
                i += 2;
                continue;
            }
            if ("+-*/^&=<>".Contains(c))
            {
                tokens.Add(new(TokenKind.Operator, c.ToString(), i++));
                continue;
            }
            throw new DaxException($"Query (line {Line(text, i)}): the character '{c}' is not valid DAX.");
        }
        tokens.Add(new(TokenKind.End, "", text.Length));
        return tokens;
    }

    private static string ReadDelimited(string text, ref int i, char open, char close)
    {
        var start = i;
        i++;
        var sb = new StringBuilder();
        while (i < text.Length)
        {
            if (text[i] == close)
            {
                if (i + 1 < text.Length && text[i + 1] == close) { sb.Append(close); i += 2; continue; }
                i++;
                return sb.ToString();
            }
            sb.Append(text[i++]);
        }
        throw new DaxException($"Query (line {Line(text, start)}): {open} is never closed.");
    }

    internal static int Line(string text, int position) => text.Take(Math.Min(position, text.Length)).Count(ch => ch == '\n') + 1;
}

// ---------------------------------------------------------------------------
// Syntax tree
// ---------------------------------------------------------------------------

public abstract record Expr;
public sealed record Literal(object? Value) : Expr;
/// <summary><c>Table[Column]</c>.</summary>
public sealed record ColumnRef(string Table, string Column) : Expr
{
    public override string ToString() => $"'{Table}'[{Column}]";
}
/// <summary><c>[Name]</c>: a measure, or a column of the row being iterated.</summary>
public sealed record BracketRef(string Name) : Expr;
/// <summary>A bare name: a table or a variable.</summary>
public sealed record NameRef(string Name) : Expr;
public sealed record Call(string Name, IReadOnlyList<Expr> Args, int Position) : Expr;
public sealed record Binary(string Op, Expr Left, Expr Right) : Expr;
public sealed record Unary(string Op, Expr Operand) : Expr;
public sealed record TableConstructor(IReadOnlyList<IReadOnlyList<Expr>> Rows) : Expr;
public sealed record VarBlock(IReadOnlyList<(string Name, Expr Value)> Vars, Expr Body) : Expr;

public sealed record QueryMeasure(string Table, string Name, Expr Body, string Text);
public sealed record OrderKey(Expr Expr, bool Descending);
public sealed record EvaluateStatement(Expr Table, IReadOnlyList<OrderKey> OrderBy);
public sealed record Query(IReadOnlyList<QueryMeasure> Measures, IReadOnlyList<(string Name, Expr Value)> Vars, IReadOnlyList<EvaluateStatement> Evaluates);

public sealed class Parser
{
    private readonly List<Token> _tokens;
    private readonly string _text;
    private int _pos;

    private Parser(string text)
    {
        _text = text;
        _tokens = Lexer.Tokenize(text);
    }

    private Token Peek(int ahead = 0) => _tokens[Math.Min(_pos + ahead, _tokens.Count - 1)];
    private Token Next() => _tokens[Math.Min(_pos++, _tokens.Count - 1)];

    private DaxException Error(string message, Token? at = null)
    {
        var t = at ?? Peek();
        return new DaxException($"Query (line {Lexer.Line(_text, t.Position)}): {message}");
    }

    private void Expect(TokenKind kind, string what)
    {
        if (Peek().Kind != kind) throw Error($"expected {what} but found {Describe(Peek())}.");
        _pos++;
    }

    private static string Describe(Token t) => t.Kind switch
    {
        TokenKind.End => "the end of the query",
        TokenKind.String => $"\"{t.Text}\"",
        TokenKind.Bracketed => $"[{t.Text}]",
        TokenKind.Quoted => $"'{t.Text}'",
        _ => $"'{t.Text}'",
    };

    public static Query ParseQuery(string text)
    {
        var p = new Parser(text);
        var measures = new List<QueryMeasure>();
        var vars = new List<(string, Expr)>();
        var evaluates = new List<EvaluateStatement>();

        if (p.Peek().Is("DEFINE"))
        {
            p.Next();
            while (true)
            {
                if (p.Peek().Is("MEASURE"))
                {
                    p.Next();
                    var start = p.Peek();
                    string table;
                    if (start.Kind is TokenKind.Identifier or TokenKind.Quoted) { table = start.Text; p.Next(); }
                    else throw p.Error("expected Table[Measure] after MEASURE.");
                    var nameToken = p.Peek();
                    p.Expect(TokenKind.Bracketed, "[Measure name]");
                    if (!p.Peek().IsOp("=")) throw p.Error("expected = after the measure name.");
                    p.Next();
                    var bodyStart = p.Peek().Position;
                    var body = p.ParseExpression();
                    var bodyEnd = p.Peek().Position;
                    measures.Add(new QueryMeasure(table, nameToken.Text, body, text[bodyStart..bodyEnd].Trim()));
                }
                else if (p.Peek().Is("VAR"))
                {
                    p.Next();
                    var name = p.Next();
                    if (name.Kind != TokenKind.Identifier) throw p.Error("expected a variable name after VAR.", name);
                    if (!p.Peek().IsOp("=")) throw p.Error("expected = after the variable name.");
                    p.Next();
                    vars.Add((name.Text, p.ParseExpression()));
                }
                else if (p.Peek().Is("COLUMN") || p.Peek().Is("TABLE") || p.Peek().Is("FUNCTION"))
                    throw p.Error($"DEFINE {p.Peek().Text.ToUpperInvariant()} is not supported by this emulator; DEFINE MEASURE and DEFINE VAR are.");
                else break;
            }
        }

        while (p.Peek().Is("EVALUATE"))
        {
            p.Next();
            var table = p.ParseExpression();
            var order = new List<OrderKey>();
            if (p.Peek().Is("ORDER") && p.Peek(1).Is("BY"))
            {
                p.Next(); p.Next();
                do
                {
                    if (order.Count > 0) p.Next();
                    var e = p.ParseExpression();
                    var desc = false;
                    if (p.Peek().Is("DESC")) { desc = true; p.Next(); }
                    else if (p.Peek().Is("ASC")) p.Next();
                    order.Add(new OrderKey(e, desc));
                } while (p.Peek().Kind == TokenKind.Comma);
            }
            if (p.Peek().Is("START") && p.Peek(1).Is("AT"))
                throw p.Error("START AT is not supported by this emulator.");
            evaluates.Add(new EvaluateStatement(table, order));
        }

        if (evaluates.Count == 0)
            throw p.Error(p.Peek().Kind == TokenKind.End ? "the query has no EVALUATE." : $"expected EVALUATE but found {Describe(p.Peek())}.");
        if (p.Peek().Kind != TokenKind.End)
            throw p.Error($"unexpected {Describe(p.Peek())}.");
        return new Query(measures, vars, evaluates);
    }

    public static Expr ParseExpression(string text)
    {
        var p = new Parser(text);
        var e = p.ParseExpression();
        if (p.Peek().Kind != TokenKind.End) throw p.Error($"unexpected {Describe(p.Peek())}.");
        return e;
    }

    // Precedence, lowest first: ||, &&, NOT, comparison/IN, &, + -, * /, ^, unary.
    private Expr ParseExpression()
    {
        if (Peek().Is("VAR")) return ParseVarBlock();
        return ParseOr();
    }

    private Expr ParseVarBlock()
    {
        var vars = new List<(string, Expr)>();
        while (Peek().Is("VAR"))
        {
            Next();
            var name = Next();
            if (name.Kind != TokenKind.Identifier) throw Error("expected a variable name after VAR.", name);
            if (!Peek().IsOp("=")) throw Error("expected = after the variable name.");
            Next();
            vars.Add((name.Text, ParseExpression()));
        }
        if (!Peek().Is("RETURN")) throw Error($"expected RETURN but found {Describe(Peek())}.");
        Next();
        return new VarBlock(vars, ParseExpression());
    }

    private Expr ParseOr()
    {
        var left = ParseAnd();
        while (Peek().IsOp("||")) { Next(); left = new Binary("||", left, ParseAnd()); }
        return left;
    }

    private Expr ParseAnd()
    {
        var left = ParseNot();
        while (Peek().IsOp("&&")) { Next(); left = new Binary("&&", left, ParseNot()); }
        return left;
    }

    private Expr ParseNot()
    {
        if (Peek().Is("NOT") && Peek(1).Kind != TokenKind.LParen)
        {
            Next();
            return new Unary("NOT", ParseNot());
        }
        return ParseComparison();
    }

    private Expr ParseComparison()
    {
        var left = ParseConcat();
        while (true)
        {
            var t = Peek();
            if (t.Kind == TokenKind.Operator && t.Text is "=" or "==" or "<>" or "<" or ">" or "<=" or ">=")
            {
                Next();
                left = new Binary(t.Text == "==" ? "==" : t.Text, left, ParseConcat());
            }
            else if (t.Is("IN"))
            {
                Next();
                left = new Binary("IN", left, ParseConcat());
            }
            else if (t.Is("NOT") && Peek(1).Is("IN"))
            {
                Next(); Next();
                left = new Unary("NOT", new Binary("IN", left, ParseConcat()));
            }
            else return left;
        }
    }

    private Expr ParseConcat()
    {
        var left = ParseAdditive();
        while (Peek().IsOp("&")) { Next(); left = new Binary("&", left, ParseAdditive()); }
        return left;
    }

    private Expr ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (Peek().IsOp("+") || Peek().IsOp("-"))
        {
            var op = Next().Text;
            left = new Binary(op, left, ParseMultiplicative());
        }
        return left;
    }

    private Expr ParseMultiplicative()
    {
        var left = ParsePower();
        while (Peek().IsOp("*") || Peek().IsOp("/"))
        {
            var op = Next().Text;
            left = new Binary(op, left, ParsePower());
        }
        return left;
    }

    private Expr ParsePower()
    {
        var left = ParseUnary();
        while (Peek().IsOp("^")) { Next(); left = new Binary("^", left, ParseUnary()); }
        return left;
    }

    private Expr ParseUnary()
    {
        if (Peek().IsOp("-")) { Next(); return new Unary("-", ParseUnary()); }
        if (Peek().IsOp("+")) { Next(); return ParseUnary(); }
        return ParsePrimary();
    }

    private Expr ParsePrimary()
    {
        var t = Next();
        switch (t.Kind)
        {
            case TokenKind.Number:
                if (!t.Text.Contains('.') && !t.Text.Contains('e') && !t.Text.Contains('E') &&
                    long.TryParse(t.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
                    return new Literal(l);
                return new Literal(double.Parse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture));
            case TokenKind.String:
                return new Literal(t.Text);
            case TokenKind.Bracketed:
                return new BracketRef(t.Text);
            case TokenKind.Quoted:
                if (Peek().Kind == TokenKind.Bracketed) return new ColumnRef(t.Text, Next().Text);
                return new NameRef(t.Text);
            case TokenKind.Identifier:
                if (Peek().Kind == TokenKind.LParen)
                {
                    Next();
                    var args = new List<Expr>();
                    if (Peek().Kind != TokenKind.RParen)
                    {
                        while (true)
                        {
                            // An empty argument (`TOPN(10, T, [x], )`) is allowed in a few places; treat it as blank.
                            if (Peek().Kind is TokenKind.Comma or TokenKind.RParen) args.Add(new Literal(null));
                            else args.Add(ParseExpression());
                            if (Peek().Kind == TokenKind.Comma) { Next(); continue; }
                            break;
                        }
                    }
                    Expect(TokenKind.RParen, ")");
                    return new Call(t.Text.ToUpperInvariant(), args, t.Position);
                }
                if (Peek().Kind == TokenKind.Bracketed) return new ColumnRef(t.Text, Next().Text);
                return new NameRef(t.Text);
            case TokenKind.LParen:
                var inner = ParseExpression();
                if (Peek().Kind == TokenKind.Comma)
                {
                    // A row in a table constructor: (a, b)
                    var items = new List<Expr> { inner };
                    while (Peek().Kind == TokenKind.Comma) { Next(); items.Add(ParseExpression()); }
                    Expect(TokenKind.RParen, ")");
                    return new TableConstructor([items]);
                }
                Expect(TokenKind.RParen, ")");
                return inner;
            case TokenKind.LBrace:
                var rows = new List<IReadOnlyList<Expr>>();
                if (Peek().Kind != TokenKind.RBrace)
                {
                    while (true)
                    {
                        var item = ParseExpression();
                        rows.Add(item is TableConstructor { Rows.Count: 1 } tuple ? tuple.Rows[0] : [item]);
                        if (Peek().Kind == TokenKind.Comma) { Next(); continue; }
                        break;
                    }
                }
                Expect(TokenKind.RBrace, "}");
                return new TableConstructor(rows);
            default:
                throw Error($"unexpected {Describe(t)}.", t);
        }
    }
}
