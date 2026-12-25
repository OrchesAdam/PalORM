namespace PalORM.SourceGen.Tests;

/// <summary>Locks down the JSON transport independently of Roslyn's model binding.</summary>
public sealed class ExternalMappingParserContractTests
{
    [Test]
    public async Task InvalidJsonAndProtocolShapes_AreRejectedWithContext()
    {
        const string head = """{"schemaVersion":1,"entities":[{""";
        const string row = """ "type":"Models.Row","table":"rows","key":"Id", """;
        const string tail = "}]}";
        (string? Json, string Expected)[] cases =
        [
            (null, "not valid UTF-8"),
            ("[]", "root must be a JSON object"),
            ("""{"schemaVersion":1}""", "missing required array property 'entities'"),
            ("""{"schemaVersion":1,"entities":[true]}""", "entities[0] must be an object"),
            (head + """ "table":"rows","key":"Id","columns":[] """ + tail, "required string property 'type'"),
            (head + """ "type":"Models.Row","key":"Id","columns":[] """ + tail, "required string property 'table'"),
            (head + """ "type":"Models.Row","table":"rows","columns":[] """ + tail, "required string property 'key'"),
            (head + row + """ "factory":null,"columns":[] """ + tail, "property 'factory' must be a non-empty string"),
            (head + row + """ "tenantAware":"yes","columns":[] """ + tail, "property 'tenantAware' must be true or false"),
            (head + row + """ "softDelete":1,"columns":[] """ + tail, "property 'softDelete' must be true or false"),
            (head + row + """ "columns":{} """ + tail, "missing required array property 'columns'"),
            (head + row + """ "columns":[] """ + tail, "must declare at least one property"),
            (head + row + """ "columns":[true] """ + tail, "columns[0] must be an object"),
            (head + row + """ "columns":[{"column":"id"}] """ + tail, "required string property 'property'"),
            (head + row + """ "columns":[{"property":"Id","column":null}] """ + tail, "property 'column' must be a non-empty string"),
            ("""{"schemaVersion":1.0,"entities":[]}""", "only integer numbers"),
            ("""{"schemaVersion":9223372036854775808,"entities":[]}""", "integer out of range"),
            ("""{"schemaVersion":-,"entities":[]}""", "expected integer digits"),
            ("""{"schemaVersion":1,"entities":[]} true""", "trailing content"),
            ("""{"schemaVersion":1,"entities":[tru]}""", "invalid literal"),
            ("{\"schemaVersion", "unterminated string"),
            ("{\"schemaVersion\\", "unterminated escape sequence"),
            ("""{"schemaVersion\q":1}""", "invalid escape"),
            ("{\"x\\u12", "truncated"),
        ];
        foreach (var item in cases)
        {
            var result = ExternalMappingParser.Parse("bad.palorm-mapping.json", item.Json);
            await Assert.That(result.Entities.ToArray().Length).IsEqualTo(0);
            string error = result.Errors.ToArray().Single();
            await Assert.That(error).Contains("bad.palorm-mapping.json");
            await Assert.That(error).Contains(item.Expected);
        }
    }

    [Test]
    public async Task JsonEscapes_AreDecodedAndOptionalColumnDefaultsToProperty()
    {
        const string text = """
            {"schemaVersion":1,"entities":[{"type":"Models.\u0052ow","table":"a\"b\\c\/d\b\f\n\r\t",
            "key":"Id","factory":"Rehydrate","tenantAware":true,"softDelete":false,
            "columns":[{"property":"Id"},{"property":"Name","column":"\u006eame"}]}]}
            """;
        var result = ExternalMappingParser.Parse("escaped.palorm-mapping.json", text);
        await Assert.That(result.Errors.ToArray().Length).IsEqualTo(0);
        ExternalEntitySpec spec = result.Entities.ToArray().Single();
        await Assert.That(spec.TypeName).IsEqualTo("Models.Row");
        await Assert.That(spec.TableName).IsEqualTo("a\"b\\c/d\b\f\n\r\t");
        await Assert.That(spec.KeyProperty).IsEqualTo("Id");
        await Assert.That(spec.FactoryMethod).IsEqualTo("Rehydrate");
        await Assert.That(spec.TenantAware).IsTrue();
        await Assert.That(spec.SoftDelete).IsFalse();
        await Assert.That(spec.Columns.ToArray()[0].ColumnName).IsEqualTo("Id");
        await Assert.That(spec.Columns.ToArray()[1].ColumnName).IsEqualTo("name");
    }

    [Test]
    public async Task InvalidSymbolBindings_RejectBeforeEmission()
    {
        const string source = """
            namespace Models
            {
                public abstract class AbstractRow { public int Id { get; set; } }
                public class NullableKey { public long? Id { get; set; } }
                public class PrivateGetter { public long Id { private get; set; } }
                public class Row {
                    public long Id { get; set; }
                    public long Hidden { private get; set; }
                    public object Unsupported { get; set; } = new();
                    public static Row Factory(long id) => new() { Id = id };
                    public static Row Factory(int id) => new() { Id = id };
                    public static object Wrong(long id) => new Row();
                    public static Row ByRef(ref long id) => new() { Id = id };
                }
            }
            """;
        var compilation = GeneratorTestHost.CreateCompilation(source, "ExternalMappingSymbolContracts");
        (string Type, string Key, string? Factory, ExternalColumnSpec[] Columns, string Expected)[] cases =
        [
            ("AbstractRow", "Id", null, [new("Id", "id")], "must be a non-generic"),
            ("NullableKey", "Id", null, [new("Id", "id")], "must not be nullable"),
            ("PrivateGetter", "Id", null, [new("Id", "id")], "must have a public getter"),
            ("Row", "Missing", null, [new("Id", "id")], "key property 'Missing' was not found"),
            ("Row", "Id", null, [new("Id", "id"), new("Id", "duplicate")], "repeats property"),
            ("Row", "Id", null, [new("Id", "id"), new("Missing", "missing")], "mapped property 'Missing' was not found"),
            ("Row", "Id", null, [new("Id", "id"), new("Hidden", "hidden")], "must have a public getter"),
            ("Row", "Id", null, [new("Id", "id"), new("Unsupported", "unsupported")], "not supported by PalORM"),
            ("Row", "Id", null, [new("Id", "id\n")], "contains a control character"),
            ("Row", "Id", "Missing", [new("Id", "id")], "was not found"),
            ("Row", "Id", "Factory", [new("Id", "id")], "is ambiguous"),
            ("Row", "Id", "Wrong", [new("Id", "id")], "must return"),
            ("Row", "Id", "ByRef", [new("Id", "id")], "must be by-value"),
        ];
        foreach (var item in cases)
        {
            var spec = new ExternalEntitySpec($"Models.{item.Type}", "rows", false, false,
                item.Key, item.Factory, new EquatableArray<ExternalColumnSpec>(item.Columns));
            bool ok = ExternalMappingBuilder.TryBuild(compilation, spec, out TableModel? model, out string? error);
            await Assert.That(ok).IsFalse();
            await Assert.That(model is null).IsTrue();
            await Assert.That(error ?? "").Contains(item.Expected);
        }
    }
}
