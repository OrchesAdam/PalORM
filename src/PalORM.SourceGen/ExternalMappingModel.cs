using System;
using System.Collections.Generic;

namespace PalORM.SourceGen;

/// <summary>外部映射声明（External Mapping Declaration，P4a crest.4）。
/// <para>用途：真实框架基类聚合无法携带 <c>[Table]/[Key]/[Column]</c> 注解（基类属性在
/// 框架程序集、领域层不引用 ORM），改由消费者程序集以 AdditionalFiles JSON
/// （<c>*.palorm-mapping.json</c>）声明表名、显式属性选择、继承/约定主键与静态工厂物化。
/// 生成器经 <c>Compilation.GetTypeByMetadataName</c> 解析实体类型后合成与注解路径同构的
/// <see cref="TableModel"/>，复用 RowFactory/CommandFactory/Migration/Registry 发射器。</para>
/// <para>协议契约（F02）：根对象必须携带整数 <c>schemaVersion</c>（当前唯一受支持版本 = 1）；
/// 任何未知字段、重复 JSON key、非法语法、不支持的版本一律 PALORM065 fail-closed，
/// 不静默忽略。JSON 解析为手写最小子集（对象/数组/字符串/整数/布尔/null），零第三方依赖
/// （Roslyn 分析器宿主对 System.Text.Json 的加载不可控）。</para></summary>
internal sealed record ExternalEntitySpec(
    string TypeName,
    string TableName,
    bool TenantAware,
    bool SoftDelete,
    string KeyProperty,
    string? FactoryMethod,
    EquatableArray<ExternalColumnSpec> Columns);

internal sealed record ExternalColumnSpec(string PropertyName, string ColumnName);

/// <summary>外部映射声明文件解析结果——失败面以错误消息列表返回（生成器 PALORM065 报错）。</summary>
internal sealed record ExternalMappingParseResult(
    EquatableArray<ExternalEntitySpec> Entities,
    EquatableArray<string> Errors)
{
    public static ExternalMappingParseResult Failed(string error)
        => new(default, new EquatableArray<string>(new[] { error }));
}

/// <summary>协议当前唯一受支持的 schema 版本（F02）。任何变更映射语法的演进必须递增。</summary>
internal static class ExternalMappingSchema
{
    public const int CurrentVersion = 1;
}

/// <summary>最小 JSON 解析器——仅覆盖外部映射声明所需语法子集。</summary>
internal static class ExternalMappingParser
{
    private static readonly string[] RootMemberNames = ["schemaVersion", "entities"];
    private static readonly string[] EntityMemberNames =
        ["type", "table", "key", "factory", "tenantAware", "softDelete", "columns"];
    private static readonly string[] ColumnMemberNames = ["property", "column"];

    public static ExternalMappingParseResult Parse(string fileName, string? text)
    {
        if (text is null)
            return ExternalMappingParseResult.Failed($"{fileName}: file content is not valid UTF-8 text");
        try
        {
            var reader = new JsonReader(text);
            JsonValue root = reader.ParseValue();
            reader.EnsureEnd();
            if (root is not JsonObject rootObject)
                return ExternalMappingParseResult.Failed($"{fileName}: root must be a JSON object");
            RejectUnknownMembers(rootObject, fileName, RootMemberNames);
            if (!rootObject.TryGet("schemaVersion", out JsonValue versionValue)
                || versionValue is not JsonNumber versionNumber)
                return ExternalMappingParseResult.Failed(
                    $"{fileName}: missing required integer property 'schemaVersion' (supported: {ExternalMappingSchema.CurrentVersion})");
            if (versionNumber.Value != ExternalMappingSchema.CurrentVersion)
                return ExternalMappingParseResult.Failed(
                    $"{fileName}: unsupported schemaVersion {versionNumber.Value} (supported: {ExternalMappingSchema.CurrentVersion})");
            if (!rootObject.TryGet("entities", out JsonValue entitiesValue) || entitiesValue is not JsonArray entitiesArray)
                return ExternalMappingParseResult.Failed($"{fileName}: missing required array property 'entities'");

            var specs = new List<ExternalEntitySpec>();
            var errors = new List<string>();
            for (int i = 0; i < entitiesArray.Items.Count; i++)
            {
                if (entitiesArray.Items[i] is not JsonObject entity)
                {
                    errors.Add($"{fileName}: entities[{i}] must be an object");
                    continue;
                }
                if (TryReadEntity(fileName, i, entity, out ExternalEntitySpec? spec, out string? error))
                    specs.Add(spec!);
                else
                    errors.Add(error!);
            }
            return new ExternalMappingParseResult(
                new EquatableArray<ExternalEntitySpec>(specs.ToArray()),
                new EquatableArray<string>(errors.ToArray()));
        }
        catch (FormatException ex)
        {
            return ExternalMappingParseResult.Failed($"{fileName}: {ex.Message}");
        }
    }

    /// <summary>F02：未知字段一律拒绝——协议没有表达能力的能力（自增、Computed、Converter 等）
    /// 只能以拼写错误或越界意图出现；静默忽略会让声明者的预期与生成的映射悄悄分叉。</summary>
    private static void RejectUnknownMembers(JsonObject obj, string prefix, string[] allowed)
    {
        foreach (KeyValuePair<string, JsonValue> member in obj.Members)
        {
            bool known = false;
            foreach (string name in allowed)
            {
                if (string.Equals(member.Key, name, StringComparison.Ordinal)) { known = true; break; }
            }
            if (!known)
                throw new FormatException($"{prefix}: unknown property '{member.Key}'");
        }
    }

    private static bool TryReadEntity(
        string fileName, int index, JsonObject entity,
        out ExternalEntitySpec? spec, out string? error)
    {
        spec = null;
        string prefix = $"{fileName}: entities[{index}]";
        try { RejectUnknownMembers(entity, prefix, EntityMemberNames); }
        catch (FormatException ex) { error = ex.Message; return false; }
        if (!TryGetString(entity, "type", prefix, out string? type, out error)) return false;
        if (!TryGetString(entity, "table", prefix, out string? table, out error)) return false;
        if (!TryGetString(entity, "key", prefix, out string? key, out error)) return false;
        if (!TryGetOptionalString(entity, "factory", prefix, out string? factory, out error)) return false;
        if (!TryGetOptionalBool(entity, "tenantAware", prefix, out bool tenantAware, out error)) return false;
        if (!TryGetOptionalBool(entity, "softDelete", prefix, out bool softDelete, out error)) return false;

        if (!entity.TryGet("columns", out JsonValue columnsValue) || columnsValue is not JsonArray columnsArray)
        {
            error = $"{prefix}: missing required array property 'columns'";
            return false;
        }
        var columns = new List<ExternalColumnSpec>();
        for (int c = 0; c < columnsArray.Items.Count; c++)
        {
            if (columnsArray.Items[c] is not JsonObject column)
            {
                error = $"{prefix}.columns[{c}] must be an object";
                return false;
            }
            try { RejectUnknownMembers(column, $"{prefix}.columns[{c}]", ColumnMemberNames); }
            catch (FormatException ex) { error = ex.Message; return false; }
            if (!TryGetString(column, "property", $"{prefix}.columns[{c}]", out string? property, out error)) return false;
            if (!TryGetOptionalString(column, "column", $"{prefix}.columns[{c}]", out string? columnName, out error)) return false;
            columns.Add(new ExternalColumnSpec(property, columnName ?? property));
        }
        if (columns.Count == 0)
        {
            error = $"{prefix}: 'columns' must declare at least one property";
            return false;
        }

        spec = new ExternalEntitySpec(
            type, table, tenantAware, softDelete, key, factory,
            new EquatableArray<ExternalColumnSpec>(columns.ToArray()));
        error = null;
        return true;
    }

    private static bool TryGetString(
        JsonObject obj, string name, string prefix, out string value, out string? error)
    {
        value = string.Empty;
        if (!obj.TryGet(name, out JsonValue raw) || raw is not JsonString s || string.IsNullOrWhiteSpace(s.Value))
        {
            error = $"{prefix}: missing or empty required string property '{name}'";
            return false;
        }
        value = s.Value;
        error = null;
        return true;
    }

    private static bool TryGetOptionalString(
        JsonObject obj, string name, string prefix, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGet(name, out JsonValue raw)) return true;
        if (raw is not JsonString s || string.IsNullOrWhiteSpace(s.Value))
        {
            error = $"{prefix}: property '{name}' must be a non-empty string when present";
            return false;
        }
        value = s.Value;
        return true;
    }

    private static bool TryGetOptionalBool(
        JsonObject obj, string name, string prefix, out bool value, out string? error)
    {
        value = false;
        error = null;
        if (!obj.TryGet(name, out JsonValue raw)) return true;
        if (raw is not JsonBool b)
        {
            error = $"{prefix}: property '{name}' must be true or false when present";
            return false;
        }
        value = b.Value;
        return true;
    }

    private abstract class JsonValue { }

    private sealed class JsonObject : JsonValue
    {
        public readonly List<KeyValuePair<string, JsonValue>> Members = new();
        public bool TryGet(string name, out JsonValue value)
        {
            foreach (var member in Members)
            {
                if (string.Equals(member.Key, name, StringComparison.Ordinal))
                {
                    value = member.Value;
                    return true;
                }
            }
            value = null!;
            return false;
        }
    }

    private sealed class JsonArray : JsonValue
    {
        public readonly List<JsonValue> Items = new();
    }

    private sealed class JsonString(string value) : JsonValue
    {
        public readonly string Value = value;
    }

    private sealed class JsonBool(bool value) : JsonValue
    {
        public readonly bool Value = value;
    }

    /// <summary>整数标量（F02：schemaVersion 专用）。小数/指数形态不属于协议文法，按语法错误拒绝。</summary>
    private sealed class JsonNumber(long value) : JsonValue
    {
        public readonly long Value = value;
    }

    private sealed class JsonNull : JsonValue
    {
        public static readonly JsonNull Instance = new();
    }

    private sealed class JsonReader(string text)
    {
        private int _position;

        public JsonValue ParseValue()
        {
            SkipWhitespace();
            if (_position >= text.Length) throw Error("unexpected end of input");
            char c = text[_position];
            return c switch
            {
                '{' => ParseObject(),
                '[' => ParseArray(),
                '"' => new JsonString(ParseString()),
                't' => ParseLiteral("true", new JsonBool(true)),
                'f' => ParseLiteral("false", new JsonBool(false)),
                'n' => ParseLiteral("null", JsonNull.Instance),
                '-' or >= '0' and <= '9' => ParseNumber(),
                _ => throw Error($"unexpected character '{c}'")
            };
        }

        public void EnsureEnd()
        {
            SkipWhitespace();
            if (_position < text.Length) throw Error("trailing content after root value");
        }

        private JsonObject ParseObject()
        {
            var result = new JsonObject();
            _position++; // {
            SkipWhitespace();
            if (Peek() == '}') { _position++; return result; }
            while (true)
            {
                SkipWhitespace();
                if (Peek() != '"') throw Error("expected property name string");
                string name = ParseString();
                // F02：重复 JSON key 一律拒绝——解析器取首值会静默丢弃后者，
                // 与声明者的书写预期分叉（典型于合并冲突残留）。
                foreach (KeyValuePair<string, JsonValue> existing in result.Members)
                {
                    if (string.Equals(existing.Key, name, StringComparison.Ordinal))
                        throw Error($"duplicate property '{name}'");
                }
                SkipWhitespace();
                Expect(':');
                JsonValue value = ParseValue();
                result.Members.Add(new KeyValuePair<string, JsonValue>(name, value));
                SkipWhitespace();
                char next = Peek();
                if (next == ',') { _position++; continue; }
                if (next == '}') { _position++; return result; }
                throw Error("expected ',' or '}' in object");
            }
        }

        private JsonArray ParseArray()
        {
            var result = new JsonArray();
            _position++; // [
            SkipWhitespace();
            if (Peek() == ']') { _position++; return result; }
            while (true)
            {
                result.Items.Add(ParseValue());
                SkipWhitespace();
                char next = Peek();
                if (next == ',') { _position++; continue; }
                if (next == ']') { _position++; return result; }
                throw Error("expected ',' or ']' in array");
            }
        }

        private JsonNumber ParseNumber()
        {
            int start = _position;
            if (Peek() == '-') _position++;
            int digitsStart = _position;
            while (_position < text.Length && text[_position] >= '0' && text[_position] <= '9') _position++;
            if (_position == digitsStart) throw Error("expected integer digits");
            if (_position < text.Length && (text[_position] == '.' || text[_position] == 'e' || text[_position] == 'E'))
                throw Error("only integer numbers are supported by this protocol");
            string token = text.Substring(start, _position - start);
            if (!long.TryParse(token, System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out long value))
                throw Error($"integer out of range: '{token}'");
            return new JsonNumber(value);
        }

        private string ParseString()
        {
            _position++; // opening quote
            var sb = new System.Text.StringBuilder();
            while (true)
            {
                if (_position >= text.Length) throw Error("unterminated string");
                char c = text[_position++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (_position >= text.Length) throw Error("unterminated escape sequence");
                char esc = text[_position++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (_position + 4 > text.Length) throw Error("truncated \\u escape");
                        sb.Append((char)Convert.ToInt32(text.Substring(_position, 4), 16));
                        _position += 4;
                        break;
                    default: throw Error($"invalid escape '\\{esc}'");
                }
            }
        }

        private JsonValue ParseLiteral(string literal, JsonValue value)
        {
            if (_position + literal.Length > text.Length
                || string.CompareOrdinal(text, _position, literal, 0, literal.Length) != 0)
                throw Error($"invalid literal (expected '{literal}')");
            _position += literal.Length;
            return value;
        }

        private void SkipWhitespace()
        {
            while (_position < text.Length && char.IsWhiteSpace(text[_position])) _position++;
        }

        private char Peek() => _position < text.Length ? text[_position] : '\0';

        private void Expect(char expected)
        {
            if (Peek() != expected) throw Error($"expected '{expected}'");
            _position++;
        }

        private FormatException Error(string message)
            => new($"{message} (at offset {_position})");
    }
}
