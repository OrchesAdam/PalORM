namespace PalORM.SourceGen.Tests;

/// <summary>PALORM060（外部映射声明诊断）：.palorm-mapping.json 无法无歧义地合成为
/// TableModel 时必须 fail-closed（Error 级）——覆盖触发/不触发对，并锁定外部映射
/// 正向发射路径（对象初始化器物化、Registry 注册）。</summary>
public sealed class ExternalMappingDiagnosticTests
{
    [Test]
    public async Task UnknownEntityType_ReportsPalorm060()
    {
        const string source = """
            namespace Models
            {
                public sealed class PresentRow
                {
                    public long Id { get; set; }
                }
            }
            """;
        const string mapping = """
            {"entities":[{"type":"Models.MissingRow","table":"missing_rows","key":"Id",
              "columns":[{"property":"Id","column":"id"}]}]}
            """;

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "ExternalMappingMissingType", null,
            [new TestAdditionalText("a.palorm-mapping.json", mapping)]);

        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM060"
            && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)).IsTrue();
    }

    [Test]
    public async Task FactoryParameterMismatch_ReportsPalorm060()
    {
        // 工厂参数与列集合不双向匹配（unexpected 无对应列）→ 歧义即 Error
        const string source = """
            namespace Models
            {
                public sealed class FactoryRow
                {
                    public long Id { get; set; }
                    public string Name { get; set; } = "";

                    private FactoryRow() { }

                    public static FactoryRow Rehydrate(long id, string unexpected)
                        => new() { Id = id, Name = unexpected };
                }
            }
            """;
        const string mapping = """
            {"entities":[{"type":"Models.FactoryRow","table":"factory_rows","key":"Id",
              "factory":"Rehydrate",
              "columns":[{"property":"Id","column":"id"},{"property":"Name","column":"name"}]}]}
            """;

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "ExternalMappingFactoryMismatch", null,
            [new TestAdditionalText("a.palorm-mapping.json", mapping)]);

        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM060"
            && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)).IsTrue();
    }

    [Test]
    public async Task ValidExternalMapping_DoesNotReportPalorm060()
    {
        const string source = """
            namespace Models
            {
                public sealed class PlainRow
                {
                    public long Id { get; set; }
                    public string Name { get; set; } = "";
                }
            }
            """;
        const string mapping = """
            {"entities":[{"type":"Models.PlainRow","table":"plain_rows","key":"Id",
              "columns":[{"property":"Id","column":"id"},{"property":"Name","column":"name"}]}]}
            """;

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "ExternalMappingValid", null,
            [new TestAdditionalText("a.palorm-mapping.json", mapping)]);

        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM060")).IsFalse();
        // 外部模型并入既有发射器：RowFactory 走对象初始化器（未声明工厂），Registry 注册
        string rowFactory = result.GeneratedSources
            .Single(pair => pair.Key.Contains("RowFactory_", StringComparison.Ordinal)).Value;
        await Assert.That(rowFactory).Contains("new global::Models.PlainRow");
        string registry = result.GeneratedSources["PalORM_Registry.g.cs"];
        await Assert.That(registry).Contains("plain_rows");
    }
}
