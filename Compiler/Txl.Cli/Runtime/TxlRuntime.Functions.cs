#nullable enable
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TxlRuntime;

// Portable expression and function engine. Used by the compiler (compile-time `set x = f(1)`), by generated apps
// (text interpolation, `(expr)` assignments, `call`) and by the engine, so all of them behave identically.

/// <summary>JSON path helpers: `user.name`, `items[0].title`, `["odd key"]`.</summary>
public static class TxlJson
{
    private static readonly Regex Segment = new(@"\[(\d+)\]|\[""([^""]*)""\]|([^.\[\]]+)", RegexOptions.CultureInvariant);

    private static List<object> Parse(string path)
    {
        var parts = new List<object>();
        path = path.Trim();
        if (path.Length == 0 || path == "$" || path == ".") return parts;
        if (path.StartsWith("$.")) path = path[2..]; else if (path.StartsWith('$')) path = path[1..];
        var consumed = 0;
        foreach (Match m in Segment.Matches(path))
        {
            if (m.Index > consumed && path[consumed..m.Index].Trim('.').Length > 0) throw new InvalidOperationException($"Bad JSON path '{path}'. Use names and indexes like items[0].title.");
            consumed = m.Index + m.Length;
            if (m.Groups[1].Success) parts.Add(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            else if (m.Groups[2].Success) parts.Add(m.Groups[2].Value);
            else parts.Add(m.Groups[3].Value.Trim());
        }
        if (path[consumed..].Trim().Trim('.').Length > 0) throw new InvalidOperationException($"Bad JSON path '{path}'. Use names and indexes like items[0].title.");
        return parts;
    }

    public static JsonNode? ParseDocument(string json)
    {
        json = json.Trim();
        if (json.Length == 0) return null;
        try { return JsonNode.Parse(json); }
        catch (JsonException e) { throw new InvalidOperationException("That is not valid JSON: " + e.Message); }
    }

    /// <summary>Turns text into a JSON node: numbers, true/false/null, objects, arrays and quoted strings keep their type; anything else is a string.</summary>
    public static JsonNode? ValueNode(string text)
    {
        var t = text.Trim();
        if (t.Length > 0 && (t[0] is '{' or '[' or '"' || t is "true" or "false" or "null" || double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out _) && !t.StartsWith('+') && !t.StartsWith('.') && !(t.Length > 1 && t[0] == '0' && char.IsDigit(t[1]))))
        {
            try { return JsonNode.Parse(t); } catch (JsonException) { }
        }
        return JsonValue.Create(text);
    }

    public static string Text(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => node.ToJsonString()
    };

    private static JsonNode? Walk(JsonNode? node, List<object> parts)
    {
        foreach (var part in parts)
        {
            if (node is null) return null;
            if (part is int index) { if (node is JsonArray array && index < array.Count) node = array[index]; else return null; }
            else if (node is JsonObject obj && obj.TryGetPropertyValue((string)part, out var child)) node = child;
            else return null;
        }
        return node;
    }

    public static string? Get(string json, string path)
    {
        var root = ParseDocument(json);
        var parts = Parse(path);
        if (parts.Count == 0) return root is null ? null : Text(root);
        var found = Walk(root, parts);
        return found is null && !ExistsNull(root, parts) ? null : Text(found);
    }

    private static bool ExistsNull(JsonNode? root, List<object> parts)
    {
        var parent = Walk(root, parts.Take(parts.Count - 1).ToList());
        return parts[^1] switch
        {
            int i => parent is JsonArray a && i < a.Count,
            string k => parent is JsonObject o && o.ContainsKey(k),
            _ => false
        };
    }

    public static string Set(string json, string path, string valueText)
    {
        var parts = Parse(path);
        if (parts.Count == 0) return (ValueNode(valueText)?.ToJsonString()) ?? "null";
        var root = string.IsNullOrWhiteSpace(json) ? null : ParseDocument(json);
        root ??= parts[0] is int ? new JsonArray() : new JsonObject();
        var node = root;
        for (var i = 0; i < parts.Count; i++)
        {
            var last = i == parts.Count - 1;
            var next = last ? ValueNode(valueText) : (parts[i + 1] is int ? new JsonArray() : (JsonNode)new JsonObject());
            if (parts[i] is int index)
            {
                if (node is not JsonArray array) throw new InvalidOperationException($"'{path}': position {i + 1} is not an array.");
                if (index > array.Count || index > 100_000) throw new InvalidOperationException($"Array index {index} is out of range (the array has {array.Count} item(s)).");
                if (index == array.Count) array.Add(next);
                else if (last) array[index] = next;
                else if (array[index] is null) array[index] = next;
                if (!last) node = array[index];
            }
            else
            {
                if (node is not JsonObject obj) throw new InvalidOperationException($"'{path}': position {i + 1} is not an object.");
                var key = (string)parts[i];
                if (last) obj[key] = next;
                else if (obj[key] is null) obj[key] = next;
                if (!last) node = obj[key];
            }
        }
        return root.ToJsonString();
    }

    public static string Remove(string json, string path)
    {
        var parts = Parse(path);
        if (parts.Count == 0) throw new InvalidOperationException("jsonRemove needs a path.");
        var root = ParseDocument(json);
        var parent = Walk(root, parts.Take(parts.Count - 1).ToList());
        switch (parts[^1])
        {
            case int i when parent is JsonArray a && i < a.Count: a.RemoveAt(i); break;
            case string k when parent is JsonObject o: o.Remove(k); break;
        }
        return root?.ToJsonString() ?? "";
    }

    public static string Count(string json, string path)
    {
        var node = Walk(ParseDocument(json), Parse(path));
        return (node switch { JsonArray a => a.Count, JsonObject o => o.Count, null => 0, _ => Text(node).Length }).ToString(CultureInfo.InvariantCulture);
    }

    public static string Keys(string json, string path)
    {
        var node = Walk(ParseDocument(json), Parse(path));
        return node is JsonObject o ? new JsonArray(o.Select(p => (JsonNode?)JsonValue.Create(p.Key)).ToArray()).ToJsonString() : "[]";
    }

    public static string Pretty(string json) => json.Trim() == "null" ? "null" : ParseDocument(json)?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "";
    public static string Minify(string json) => json.Trim() == "null" ? "null" : ParseDocument(json)?.ToJsonString() ?? "";
    public static bool IsValid(string json) { try { JsonDocument.Parse(json).Dispose(); return true; } catch (JsonException) { return false; } }
    public static string Quote(string text) => JsonValue.Create(text)!.ToJsonString();

    /// <summary>Items of a JSON array, or of a comma separated list when the text is not JSON.</summary>
    public static List<string> Items(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return new List<string>();
        if (text.StartsWith('[') && text.EndsWith(']'))
        {
            try { if (JsonNode.Parse(text) is JsonArray array) return array.Select(Text).ToList(); } catch (JsonException) { }
            text = text[1..^1];
        }
        return text.Split(',').Select(x => x.Trim().Trim('"', '\'')).Where(x => x.Length > 0).ToList();
    }
}

/// <summary>A compiled set of user functions (`function = name(a, b) (` ... `)`).</summary>
public sealed class TxlFunctionTable
{
    private readonly Dictionary<string, TxlRoutine> map = new(StringComparer.OrdinalIgnoreCase);
    public TxlFunctionTable(IEnumerable<TxlRoutine> functions) { foreach (var f in functions) map[f.Name] = f; }
    public static readonly TxlFunctionTable Empty = new(Array.Empty<TxlRoutine>());
    public bool TryGet(string name, out TxlRoutine function) => map.TryGetValue(name, out function!);
    public int Count => map.Count;

    private const int MaxDepth = 32;
    private const long MaxSteps = 500_000;

    /// <summary>Calls a function and returns every value of its `return` (one value for a plain return).</summary>
    public IReadOnlyList<string> Call(string name, IReadOnlyList<string> args, int depth = 0)
    {
        if (!map.TryGetValue(name, out var function)) throw new InvalidOperationException($"Unknown function '{name}'.");
        if (depth >= MaxDepth) throw new InvalidOperationException($"Function calls are nested more than {MaxDepth} deep (is '{name}' calling itself forever?).");
        if (args.Count != function.Parameters.Count) throw new InvalidOperationException($"Function '{name}' expects {function.Parameters.Count} argument(s) but received {args.Count}.");
        var run = new Run(this, function, depth);
        for (var i = 0; i < args.Count; i++) run.Vars[function.Parameters[i]] = args[i];
        var flow = run.Exec(function.Body);
        _ = flow;
        return run.Result ?? new List<string> { "" };
    }

    /// <summary>Single-string form: one value as is, several values as a JSON array.</summary>
    public string CallText(string name, IReadOnlyList<string> args, int depth = 0)
    {
        var values = Call(name, args, depth);
        return values.Count == 1 ? values[0] : new JsonArray(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()).ToJsonString();
    }

    private enum Flow { Next, Break, Continue, Return }

    private sealed class Run
    {
        private readonly TxlFunctionTable table; private readonly TxlRoutine function; private readonly int depth; private long steps;
        public readonly Dictionary<string, string> Vars = new(StringComparer.OrdinalIgnoreCase);
        public List<string>? Result;
        public Run(TxlFunctionTable table, TxlRoutine function, int depth) { this.table = table; this.function = function; this.depth = depth; }

        private string Eval(string expression, int line) => Evaluate(expression, line);
        private string Evaluate(string expression, int line)
        {
            try { return TxlExpression.Evaluate(expression, name => Vars.TryGetValue(name, out var v) ? v : null, table, depth + 1); }
            catch (InvalidOperationException e) { throw new InvalidOperationException($"{e.Message} (function '{function.Name}', line {line})"); }
        }

        public Flow Exec(List<TxlStep>? body)
        {
            if (body is null) return Flow.Next;
            foreach (var step in body)
            {
                if (++steps > MaxSteps) throw new InvalidOperationException($"Function '{function.Name}' ran for too long (is there a loop that never ends?).");
                switch (step.Kind)
                {
                    case "return":
                        var parts = TxlExpression.SplitTop(step.Args).ToList();
                        // `return = Hello, ${name}` is one text; `return = a, b` returns two values.
                        if (parts.Count > 1 && parts.Any(p => Regex.IsMatch(p.Trim(), @"^[A-Za-z_]\w*$") && !Vars.ContainsKey(p.Trim()) && p.Trim() is not ("true" or "false"))) parts = new() { step.Args };
                        Result = parts.Select(part => Eval(part, step.Line)).ToList();
                        return Flow.Return;
                    case "break": return Flow.Break;
                    case "continue": return Flow.Continue;
                    case "if":
                    {
                        var flow = Exec(TxlExpression.IsTrue(Eval(step.Args, step.Line)) ? step.Body : step.Else);
                        if (flow != Flow.Next) return flow;
                        break;
                    }
                    case "while":
                        while (TxlExpression.IsTrue(Eval(step.Args, step.Line)))
                        {
                            if (++steps > MaxSteps) throw new InvalidOperationException($"Function '{function.Name}' ran for too long (is there a loop that never ends?).");
                            var flow = Exec(step.Body);
                            if (flow == Flow.Break) break;
                            if (flow == Flow.Return) return flow;
                        }
                        break;
                    case "repeat":
                    {
                        var count = (int)Math.Clamp(TxlExpression.ToNumber(Eval(step.Args, step.Line)), 0, 100_000);
                        for (var i = 0; i < count; i++)
                        {
                            if (++steps > MaxSteps) throw new InvalidOperationException($"Function '{function.Name}' ran for too long (is there a loop that never ends?).");
                            Vars["index"] = i.ToString(CultureInfo.InvariantCulture);
                            var flow = Exec(step.Body);
                            if (flow == Flow.Break) break;
                            if (flow == Flow.Return) return flow;
                        }
                        break;
                    }
                    case "for":
                    {
                        var items = TxlJson.Items(Eval(step.Args, step.Line));
                        for (var i = 0; i < items.Count; i++)
                        {
                            if (++steps > MaxSteps) throw new InvalidOperationException($"Function '{function.Name}' ran for too long (is there a loop that never ends?).");
                            Vars[step.Var ?? "item"] = items[i]; Vars["index"] = i.ToString(CultureInfo.InvariantCulture);
                            var flow = Exec(step.Body);
                            if (flow == Flow.Break) break;
                            if (flow == Flow.Return) return flow;
                        }
                        break;
                    }
                    case "op": Assign(step); break;
                    default: throw new InvalidOperationException($"'{step.Kind}' cannot be used inside a function (line {step.Line}). Functions can use let, assignments, if, while, repeat, for and return.");
                }
            }
            return Flow.Next;
        }

        private void Assign(TxlStep step)
        {
            switch (step.Name.ToLowerInvariant())
            {
                case "let": case "set":
                {
                    var parts = TxlExpression.SplitTop(step.Args);
                    if (parts.Count < 2) { Vars[parts[0].Trim()] = ""; break; }
                    Vars[parts[0].Trim()] = Eval(string.Join(",", parts.Skip(1)), step.Line);
                    break;
                }
                case "assign":
                {
                    var at = step.Args.IndexOf(TxlArgs.AssignSeparator);
                    Vars[step.Args[..at].Trim()] = Eval(step.Args[(at + 1)..], step.Line);
                    break;
                }
                case "assignadd": case "assignsub": case "assignmul": case "assigndiv":
                {
                    var at = step.Args.IndexOf(TxlArgs.AssignSeparator);
                    var name = step.Args[..at].Trim();
                    Vars[name] = TxlExpression.Combine(step.Name.ToLowerInvariant(), Vars.GetValueOrDefault(name, ""), Eval(step.Args[(at + 1)..], step.Line));
                    break;
                }
                default: throw new InvalidOperationException($"'{step.Name}' cannot be used inside a function (line {step.Line}). Functions are pure: they can use let, assignments, if, while, repeat, for and return.");
            }
        }
    }

    /// <summary>Returns problems with a function body that can be found without running it.</summary>
    public static IEnumerable<(int Line, string Message)> Check(IEnumerable<TxlStep>? steps)
    {
        if (steps is null) yield break;
        foreach (var step in steps)
        {
            if (step.Kind is "start" or "await" or "try" or "parallel" or "timeout" or "throw" or "lock")
                yield return (step.Line, $"`{step.Kind}` cannot be used inside a function. Functions are pure: let, assignments, if, while, repeat, for and return.");
            else if (step.Kind == "op" && step.Name.ToLowerInvariant() is not ("let" or "set" or "assign" or "assignadd" or "assignsub" or "assignmul" or "assigndiv"))
                yield return (step.Line, $"`{step.Name}` is an action, and functions cannot run actions. Put it in an async routine or action block instead.");
            foreach (var problem in Check(step.Body)) yield return problem;
            foreach (var problem in Check(step.Else)) yield return problem;
        }
    }
}

/// <summary>An error while evaluating a well-formed expression; it must not be mistaken for plain text.</summary>
public sealed class TxlEvalException : InvalidOperationException { public TxlEvalException(string message) : base(message) { } }

public static class TxlExpression
{
    public static bool IsTrue(string text)
    {
        text = text.Trim();
        return text.Length > 0 && text != "0" && !text.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    public static double ToNumber(string text)
        => double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : throw new TxlEvalException($"'{text}' is not a number.");

    public static bool IsNumber(string text) => double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n);

    public static string Format(double number)
    {
        if (!double.IsFinite(number)) throw new TxlEvalException("The result is not a finite number (check for division by zero).");
        if (number == Math.Floor(number) && Math.Abs(number) < 1e15) return ((long)number).ToString(CultureInfo.InvariantCulture);
        return number.ToString("0.###############", CultureInfo.InvariantCulture);
    }

    /// <summary>+=, -=, *=, /= on text values: numbers calculate, JSON arrays add/remove an item, anything else joins text.</summary>
    public static string Combine(string op, string current, string value)
    {
        current = current.Trim();
        if (current.StartsWith('[') && current.EndsWith(']') && op is "assignadd" or "assignsub")
        {
            if (JsonNode.Parse(current) is JsonArray array)
            {
                if (op == "assignadd") array.Add(TxlJson.ValueNode(value));
                else for (var i = array.Count - 1; i >= 0; i--) if (string.Equals(TxlJson.Text(array[i]), value.Trim(), StringComparison.OrdinalIgnoreCase)) { array.RemoveAt(i); break; }
                return array.ToJsonString();
            }
        }
        if (op == "assignadd" && !(IsNumber(value) && (current.Length == 0 || IsNumber(current)))) return current + value;
        if (!IsNumber(value)) throw new InvalidOperationException($"'{value}' is not a number, so it cannot be used with -=, *= or /=.");
        var left = current.Length == 0 ? 0 : IsNumber(current) ? ToNumber(current) : throw new InvalidOperationException($"The current value '{current}' is not a number.");
        var right = ToNumber(value);
        return Format(op switch
        {
            "assignadd" => left + right,
            "assignsub" => left - right,
            "assignmul" => left * right,
            _ => right == 0 ? throw new DivideByZeroException("Cannot divide by zero.") : left / right
        });
    }

    /// <summary>Splits at top-level commas (outside quotes and brackets).</summary>
    public static List<string> SplitTop(string text)
    {
        var result = new List<string>(); var depth = 0; var quote = '\0'; var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0') { if (c == quote && text[i - 1] != '\\') quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth--;
            else if (c == ',' && depth == 0) { result.Add(text[start..i].Trim()); start = i + 1; }
        }
        result.Add(text[start..].Trim());
        return result;
    }

    // ----- evaluator --------------------------------------------------------------------------------------------

    private enum T { Number, String, Name, Op, Open, Close, Comma, End }
    private readonly record struct Tok(T Type, string Text);

    private static List<Tok> Tokenize(string s)
    {
        var tokens = new List<Tok>(); var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '$' && i + 1 < s.Length && s[i + 1] == '{')
            {
                var close = s.IndexOf('}', i);
                if (close < 0) throw new InvalidOperationException("Missing } in ${...}.");
                tokens.Add(new Tok(T.Name, s[(i + 2)..close].Trim())); i = close + 1; continue;
            }
            if (char.IsDigit(c) || (c == '.' && i + 1 < s.Length && char.IsDigit(s[i + 1])))
            {
                var j = i; while (j < s.Length && (char.IsDigit(s[j]) || s[j] == '.')) j++;
                tokens.Add(new Tok(T.Number, s[i..j])); i = j; continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                var j = i; while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] is '_' or '.')) j++;
                tokens.Add(new Tok(T.Name, s[i..j])); i = j; continue;
            }
            if (c is '"' or '\'')
            {
                var sb = new StringBuilder(); var j = i + 1;
                while (j < s.Length && s[j] != c)
                {
                    if (s[j] == '\\' && j + 1 < s.Length) { j++; sb.Append(s[j] switch { 'n' => '\n', 't' => '\t', _ => s[j] }); }
                    else sb.Append(s[j]);
                    j++;
                }
                if (j >= s.Length) throw new InvalidOperationException("A quoted text is missing its closing quote.");
                tokens.Add(new Tok(T.String, sb.ToString())); i = j + 1; continue;
            }
            if (c == '(') { tokens.Add(new Tok(T.Open, "(")); i++; continue; }
            if (c == ')') { tokens.Add(new Tok(T.Close, ")")); i++; continue; }
            if (c == ',') { tokens.Add(new Tok(T.Comma, ",")); i++; continue; }
            var two = i + 1 < s.Length ? s.Substring(i, 2) : "";
            if (two is "==" or "!=" or "<=" or ">=" or "&&" or "||") { tokens.Add(new Tok(T.Op, two)); i += 2; continue; }
            if ("+-*/%<>=!".IndexOf(c) >= 0) { tokens.Add(new Tok(T.Op, c.ToString())); i++; continue; }
            throw new InvalidOperationException($"Unexpected '{c}' in expression '{s}'.");
        }
        tokens.Add(new Tok(T.End, ""));
        return tokens;
    }

    public static string Evaluate(string expression, Func<string, string?> lookup, TxlFunctionTable? functions = null, int depth = 0)
    {
        if (expression.Trim().Length == 0) return "";
        try
        {
            var parser = new ExprParser(Tokenize(expression), lookup, functions ?? TxlFunctionTable.Empty, depth);
            var value = parser.ParseAll();
            return value;
        }
        catch (InvalidOperationException e) when (e is not TxlEvalException && LooksLikePlainText(expression))
        {
            // Plain words such as `not found` are text, not an expression.
            return TxlText.Interpolate(expression, lookup, functions, depth);
        }
    }

    private static bool LooksLikePlainText(string expression) => !expression.Contains('(') && !expression.Contains('"') && !expression.Contains('\'');

    private sealed class ExprParser
    {
        private int skip; // > 0 while consuming a decided && / || right-hand side without evaluating it
        private readonly List<Tok> tokens; private int pos; private readonly Func<string, string?> lookup; private readonly TxlFunctionTable functions; private readonly int depth;
        public ExprParser(List<Tok> tokens, Func<string, string?> lookup, TxlFunctionTable functions, int depth) { this.tokens = tokens; this.lookup = lookup; this.functions = functions; this.depth = depth; }
        private Tok Peek => tokens[pos];
        private bool IsOp(string op) => Peek.Type == T.Op && Peek.Text == op;

        public string ParseAll()
        {
            var value = Or();
            if (Peek.Type != T.End) throw new InvalidOperationException($"Unexpected '{Peek.Text}' in expression.");
            return value;
        }

        private string Or() { var left = And(); while (IsOp("||")) { pos++; if (skip == 0 && IsTrue(left)) { skip++; try { And(); } finally { skip--; } left = "true"; } else { var right = And(); left = Bool(IsTrue(left) || IsTrue(right)); } } return left; }
        private string And() { var left = Not(); while (IsOp("&&")) { pos++; if (skip == 0 && !IsTrue(left)) { skip++; try { Not(); } finally { skip--; } left = "false"; } else { var right = Not(); left = Bool(IsTrue(left) && IsTrue(right)); } } return left; }
        private string Not() { if (IsOp("!")) { pos++; return Bool(!IsTrue(Not())); } return Compare(); }
        private static string Bool(bool b) => b ? "true" : "false";

        private string Compare()
        {
            var left = Add();
            if (Peek.Type == T.Op && Peek.Text is "==" or "=" or "!=" or "<" or ">" or "<=" or ">=")
            {
                var op = tokens[pos++].Text; var right = Add();
                if (IsNumber(left) && IsNumber(right))
                {
                    double a = ToNumber(left), b = ToNumber(right);
                    return Bool(op switch { "==" or "=" => a == b, "!=" => a != b, "<" => a < b, ">" => a > b, "<=" => a <= b, _ => a >= b });
                }
                var cmp = string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
                return Bool(op switch { "==" or "=" => cmp == 0, "!=" => cmp != 0, "<" => cmp < 0, ">" => cmp > 0, "<=" => cmp <= 0, _ => cmp >= 0 });
            }
            return left;
        }

        private string Add()
        {
            var left = Mul();
            while (Peek.Type == T.Op && Peek.Text is "+" or "-")
            {
                var op = tokens[pos++].Text; var right = Mul();
                if (skip > 0) { left = "0"; continue; }
                if (op == "+" && !(IsNumber(left) && IsNumber(right))) left += right;
                else left = Format(op == "+" ? ToNumber(left) + ToNumber(right) : ToNumber(left) - ToNumber(right));
            }
            return left;
        }

        private string Mul()
        {
            var left = Unary();
            while (Peek.Type == T.Op && Peek.Text is "*" or "/" or "%")
            {
                var op = tokens[pos++].Text; var right = Unary();
                if (skip > 0) { left = "0"; continue; }
                double a = ToNumber(left), b = ToNumber(right);
                if (op != "*" && b == 0) throw new DivideByZeroException("Cannot divide by zero.");
                left = Format(op == "*" ? a * b : op == "/" ? a / b : a % b);
            }
            return left;
        }

        private string Unary()
        {
            if (IsOp("-")) { pos++; return Format(-ToNumber(Unary())); }
            return Primary();
        }

        private string Primary()
        {
            var t = tokens[pos++];
            switch (t.Type)
            {
                case T.Number: return t.Text;
                case T.String: return t.Text;
                case T.Open: { var v = Or(); Expect(T.Close, ")"); return v; }
                case T.Name:
                {
                    if (Peek.Type == T.Open && !t.Text.Contains('.'))
                    {
                        pos++;
                        var args = new List<string>();
                        if (Peek.Type != T.Close) { args.Add(Or()); while (Peek.Type == T.Comma) { pos++; args.Add(Or()); } }
                        Expect(T.Close, ")");
                        return CallFunction(t.Text, args);
                    }
                    return Variable(t.Text);
                }
                default: throw new InvalidOperationException(t.Type == T.End ? "The expression ends too early." : $"Unexpected '{t.Text}' in expression.");
            }
        }

        private void Expect(T type, string text) { if (Peek.Type != type) throw new InvalidOperationException($"Expected '{text}' in expression."); pos++; }

        private string Variable(string name)
        {
            if (skip > 0) return "0";
            if (name.Equals("true", StringComparison.OrdinalIgnoreCase)) return "true";
            if (name.Equals("false", StringComparison.OrdinalIgnoreCase)) return "false";
            var direct = lookup(name);
            if (direct is not null) return direct;
            var dot = name.IndexOf('.');
            if (dot > 0 && lookup(name[..dot]) is { } json)
            {
                var member = TxlJson.Get(json, name[(dot + 1)..]);
                if (member is not null) return member;
            }
            return name;   // unknown bare words are text
        }

        private string CallFunction(string name, List<string> args)
        {
            if (skip > 0) return "0";
            if (functions.TryGet(name, out _)) return functions.CallText(name, args, depth);
            return Builtin(name.ToLowerInvariant(), args, name);
        }

        private static string Arg(List<string> a, int i, string fn) => i < a.Count ? a[i] : throw new InvalidOperationException($"{fn}() needs at least {i + 1} argument(s).");

        private static string Builtin(string fn, List<string> a, string display)
        {
            switch (fn)
            {
                case "abs": return Format(Math.Abs(ToNumber(Arg(a, 0, display))));
                case "min": return Format(a.Select(ToNumber).DefaultIfEmpty(0).Min());
                case "max": return Format(a.Select(ToNumber).DefaultIfEmpty(0).Max());
                case "round": return Format(Math.Round(ToNumber(Arg(a, 0, display)), a.Count > 1 ? (int)Math.Clamp(ToNumber(a[1]), 0, 12) : 0, MidpointRounding.AwayFromZero));
                case "floor": return Format(Math.Floor(ToNumber(Arg(a, 0, display))));
                case "ceil": return Format(Math.Ceiling(ToNumber(Arg(a, 0, display))));
                case "sqrt": return Format(Math.Sqrt(ToNumber(Arg(a, 0, display))));
                case "pow": return Format(Math.Pow(ToNumber(Arg(a, 0, display)), ToNumber(Arg(a, 1, display))));
                case "len": case "length": return Arg(a, 0, display).Length.ToString(CultureInfo.InvariantCulture);
                case "upper": return Arg(a, 0, display).ToUpperInvariant();
                case "lower": return Arg(a, 0, display).ToLowerInvariant();
                case "trim": return Arg(a, 0, display).Trim();
                case "str": case "text": return Arg(a, 0, display);
                case "num": return Format(ToNumber(Arg(a, 0, display)));
                case "substr":
                {
                    var text = Arg(a, 0, display); var start = (int)Math.Clamp(ToNumber(Arg(a, 1, display)), 0, text.Length);
                    var length = a.Count > 2 ? (int)Math.Clamp(ToNumber(a[2]), 0, text.Length - start) : text.Length - start;
                    return text.Substring(start, length);
                }
                case "replace": return Arg(a, 0, display).Replace(Arg(a, 1, display), Arg(a, 2, display), StringComparison.Ordinal);
                case "contains": return Bool(Arg(a, 0, display).Contains(Arg(a, 1, display), StringComparison.OrdinalIgnoreCase));
                case "startswith": return Bool(Arg(a, 0, display).StartsWith(Arg(a, 1, display), StringComparison.OrdinalIgnoreCase));
                case "endswith": return Bool(Arg(a, 0, display).EndsWith(Arg(a, 1, display), StringComparison.OrdinalIgnoreCase));
                case "indexof": return Arg(a, 0, display).IndexOf(Arg(a, 1, display), StringComparison.OrdinalIgnoreCase).ToString(CultureInfo.InvariantCulture);
                case "iif": case "choose": return IsTrue(Arg(a, 0, display)) ? Arg(a, 1, display) : Arg(a, 2, display);
                case "count": return TxlJson.Items(Arg(a, 0, display)).Count.ToString(CultureInfo.InvariantCulture);
                case "json": return TxlJson.Get(Arg(a, 0, display), Arg(a, 1, display)) ?? "";
                default: throw new InvalidOperationException($"Unknown function '{display}'. Define it with `function = {display}(...) (`, or use one of: abs, min, max, round, floor, ceil, sqrt, pow, len, upper, lower, trim, substr, replace, contains, startsWith, endsWith, indexOf, iif, count, json.");
            }
        }
    }
}

public static class TxlText
{
    private static readonly Regex Hole = new(@"\$\{([^{}]+)\}", RegexOptions.CultureInvariant);
    private static readonly Regex Plain = new(@"^[A-Za-z_][\w.]*$", RegexOptions.CultureInvariant);

    /// <summary>Replaces `${name}` and `${expression}` in text. Plain names look up a value; anything else is evaluated (`${price * qty}`, `${double(21)}`).</summary>
    public static string Interpolate(string text, Func<string, string?> lookup, TxlFunctionTable? functions = null, int depth = 0)
    {
        if (text.IndexOf("${", StringComparison.Ordinal) < 0) return text;
        return Hole.Replace(text, m =>
        {
            var inner = m.Groups[1].Value.Trim();
            if (Plain.IsMatch(inner))
            {
                var direct = lookup(inner);
                if (direct is not null) return direct;
                var dot = inner.IndexOf('.');
                if (dot > 0 && lookup(inner[..dot]) is { } json) return TxlJson.Get(json, inner[(dot + 1)..]) ?? "";
                return "";
            }
            try { return TxlExpression.Evaluate(inner, lookup, functions, depth + 1); }
            catch (InvalidOperationException) { return ""; }
        });
    }

    /// <summary>Names used inside `${...}` holes (for reactive text).</summary>
    public static IEnumerable<string> References(string text)
    {
        foreach (Match m in Hole.Matches(text))
            foreach (Match id in Regex.Matches(m.Groups[1].Value, @"[A-Za-z_][\w]*"))
                yield return id.Value;
    }
}
