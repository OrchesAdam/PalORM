namespace PalORM.SourceGen.Tests;

/// <summary>PALORM090（外部映射声明诊断，crest.4）：.palorm-mapping.json 无法无歧义地合成为
/// TableModel 时必须 fail-closed（Error 级）。覆盖矩阵：
/// F02 协议严格性（schemaVersion / 重复 key / 未知字段 / 非法语法 / 重复列名）、
/// F01 静态工厂绑定（双射 + CLR 类型与可空性严格匹配 + 忽略大小写歧义）、
/// F03 共享校验权威（外部模型不携带协议外能力）、F04 租户/软删结构校验，
/// 以及正向发射路径（工厂物化按 ordinal 绑定、对象初始化器、Registry 注册）。</summary>
public sealed class ExternalMappingDiagnosticTests
{
    [Test]
    public async Task UnknownEntityType_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            SimpleRowSource, "ExternalMappingMissingType",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.MissingRow","table":"missing_rows","key":"Id",
              "columns":[{"property":"Id","column":"id"}]}]}
            """);

        await AssertPalorm065(result);
    }

    // ── F02：协议严格性 ──

    [Test]
    public async Task MissingSchemaVersion_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            SimpleRowSource, "MissingSchemaVersion",
            """
            {"entities":[{"type":"Models.PlainRow","table":"plain_rows","key":"Id",
              "columns":[{"property":"Id","column":"id"}]}]}
            """);

        await AssertPalorm065(result);
    }

    [Test]
    public async Task UnsupportedSchemaVersion_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            SimpleRowSource, "UnsupportedSchemaVersion",
            """
            {"schemaVersion":2,"entities":[{"type":"Models.PlainRow","table":"plain_rows","key":"Id",
              "columns":[{"property":"Id","column":"id"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM090"
            && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("unsupported schemaVersion 2", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task DuplicateJsonProperty_ReportsPalorm065()
    {
        // 合并冲突残留的典型形态：同一对象出现两次 "type"——取首值会静默丢弃后者。
        GeneratorTestHost.GeneratorResult result = Run(
            SimpleRowSource, "DuplicateJsonProperty",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.PlainRow","type":"Models.PlainRow",
              "table":"plain_rows","key":"Id","columns":[{"property":"Id","column":"id"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("duplicate property 'type'", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task UnknownRootProperty_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            SimpleRowSource, "UnknownRootProperty",
            """
            {"schemaVersion":1,"entity":[],"entities":[{"type":"Models.PlainRow","table":"plain_rows","key":"Id",
              "columns":[{"property":"Id","column":"id"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("unknown property 'entity'", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task UnknownEntityProperty_ReportsPalorm065()
    {
        // 协议外的能力词汇（自增）不得被静默忽略——必须显式拒绝（F03 的协议层表现）。
        GeneratorTestHost.GeneratorResult result = Run(
            SimpleRowSource, "UnknownEntityProperty",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.PlainRow","table":"plain_rows","key":"Id",
              "autoIncrement":true,
              "columns":[{"property":"Id","column":"id"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("unknown property 'autoIncrement'", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task UnknownColumnProperty_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            SimpleRowSource, "UnknownColumnProperty",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.PlainRow","table":"plain_rows","key":"Id",
              "columns":[{"property":"Id","column":"id","nullable":true}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("unknown property 'nullable'", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task DuplicateColumnNames_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            TwoPropertySource, "DuplicateColumnNames",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.TwoPropRow","table":"two_prop_rows","key":"Id",
              "columns":[{"property":"Id","column":"id"},{"property":"Name","column":"ID"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))).IsTrue();
    }

    [Test]
    public async Task MalformedSyntax_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            SimpleRowSource, "MalformedSyntax",
            """
            {"schemaVersion":1,"entities":[
            """);

        await AssertPalorm065(result);
    }

    // ── F01：静态工厂绑定 ──

    [Test]
    public async Task FactoryParameterWithoutMatchingProperty_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            """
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
            """, "FactoryParamUnmatched",
            FactoryMapping("Rehydrate"));

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("has no matching mapped property", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task FactoryParameterTypeMismatch_ReportsPalorm065()
    {
        // 参数 long vs 属性 int：读表达式按属性类型生成，类型不一致会静默截断/装箱错位。
        GeneratorTestHost.GeneratorResult result = Run(
            """
            namespace Models
            {
                public sealed class FactoryRow
                {
                    public int Id { get; set; }
                    private FactoryRow() { }
                    public static FactoryRow Rehydrate(long id)
                        => new() { Id = (int)id };
                }
            }
            """, "FactoryParamTypeMismatch",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.FactoryRow","table":"factory_rows","key":"Id",
              "factory":"Rehydrate",
              "columns":[{"property":"Id","column":"id"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("does not match the mapped property", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task FactoryParameterNullabilityMismatch_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            """
            namespace Models
            {
                public sealed class FactoryRow
                {
                    public long Id { get; set; }
                    public string Name { get; set; } = "";
                    private FactoryRow() { }
                    public static FactoryRow Rehydrate(long id, string? name)
                        => new() { Id = id, Name = name ?? "" };
                }
            }
            """, "FactoryParamNullabilityMismatch",
            FactoryMapping("Rehydrate"));

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("nullability must match exactly", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task FactoryParameterCaseInsensitiveAmbiguity_ReportsPalorm065()
    {
        // Name 与 NAME 均为映射属性：参数 name 忽略大小写命中两个属性——歧义拒绝。
        GeneratorTestHost.GeneratorResult result = Run(
            """
            namespace Models
            {
                public sealed class FactoryRow
                {
                    public long Id { get; set; }
                    public string Name { get; set; } = "";
                    public string NAME { get; set; } = "";
                    private FactoryRow() { }
                    public static FactoryRow Rehydrate(long id, string name, string upper)
                        => new() { Id = id, Name = name, NAME = upper };
                }
            }
            """, "FactoryParamCaseAmbiguity",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.FactoryRow","table":"factory_rows","key":"Id",
              "factory":"Rehydrate",
              "columns":[{"property":"Id","column":"id"},{"property":"Name","column":"name"},{"property":"NAME","column":"upper_name"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("matches multiple mapped properties", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task FactoryParameterDuplicateBinding_ReportsPalorm065()
    {
        // 参数 Id 与 id 都命中属性 Id（C# 允许大小写不同的参数名）——同一列被两个参数消费。
        GeneratorTestHost.GeneratorResult result = Run(
            """
            namespace Models
            {
                public sealed class FactoryRow
                {
                    public long Id { get; set; }
                    private FactoryRow() { }
                    public static FactoryRow Rehydrate(long Id, long id)
                        => new() { Id = Id + id };
                }
            }
            """, "FactoryParamDuplicateBinding",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.FactoryRow","table":"factory_rows","key":"Id",
              "factory":"Rehydrate",
              "columns":[{"property":"Id","column":"id"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("must accept every mapped property exactly once", StringComparison.Ordinal)
            || d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("duplicate binding", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task NoFactoryWithPrivateSetter_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            """
            namespace Models
            {
                public sealed class PrivateSetRow
                {
                    public long Id { get; private set; }
                    public string Name { get; private set; } = "";
                    private PrivateSetRow() { }
                }
            }
            """, "NoFactoryPrivateSetter",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.PrivateSetRow","table":"private_rows","key":"Id",
              "columns":[{"property":"Id","column":"id"},{"property":"Name","column":"name"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("needs a public setter", StringComparison.Ordinal))).IsTrue();
    }

    // ── F04：租户 / 软删结构校验 ──

    [Test]
    public async Task TenantAwareWithoutTenantColumn_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            TwoPropertySource, "TenantWithoutColumn",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.TwoPropRow","table":"two_prop_rows","key":"Id",
              "tenantAware":true,
              "columns":[{"property":"Id","column":"id"},{"property":"Name","column":"name"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("must map a column named 'tenant_id'", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task TenantColumnNullable_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            """
            namespace Models
            {
                public sealed class TenantRow
                {
                    public long Id { get; set; }
                    public System.Guid? TenantId { get; set; }
                }
            }
            """, "TenantColumnNullable",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.TenantRow","table":"tenant_rows","key":"Id",
              "tenantAware":true,
              "columns":[{"property":"Id","column":"id"},{"property":"TenantId","column":"tenant_id"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("non-nullable", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task SoftDeleteWithoutDeletedAtColumn_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            TwoPropertySource, "SoftDeleteWithoutColumn",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.TwoPropRow","table":"two_prop_rows","key":"Id",
              "softDelete":true,
              "columns":[{"property":"Id","column":"id"},{"property":"Name","column":"name"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("must map a column named 'deleted_at'", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task SoftDeleteColumnNotNullableTimestamp_ReportsPalorm065()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            """
            namespace Models
            {
                public sealed class SoftRow
                {
                    public long Id { get; set; }
                    public System.DateTime DeletedAt { get; set; }
                }
            }
            """, "SoftDeleteNotNullable",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.SoftRow","table":"soft_rows","key":"Id",
              "softDelete":true,
              "columns":[{"property":"Id","column":"id"},{"property":"DeletedAt","column":"deleted_at"}]}]}
            """);

        await AssertPalorm065(result);
        await Assert.That(result.Diagnostics.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Contains("nullable System.DateTime", StringComparison.Ordinal))).IsTrue();
    }

    // ── F03：属性路径共享校验（重复列名 → PALORM045 兜底，不发射） ──

    [Test]
    public async Task AttributeEntityWithDuplicateColumnNames_IsSkippedWithPalorm045()
    {
        const string source = """
            using PalORM;

            namespace Models
            {
                [Table("attr_dup")]
                public sealed class AttrDupRow
                {
                    [Key, Column("id")] public long Id { get; set; }
                    [Column("ID")] public string Name { get; set; } = "";
                }
            }
            """;

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(source, "AttributeDupColumns");

        // G-05 自守卫（上游 7.2+）在 FromContext 即拦截重复列并跳过实体，
        // 消息走 PALORM021 口径；F03 共享校验对同一形态保持同义（外部映射路径仍由它兜底）。
        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM045"
            && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("map to column", StringComparison.OrdinalIgnoreCase))).IsTrue();
        await Assert.That(result.GeneratedSources.Any(pair => pair.Key.Contains("RowFactory_", StringComparison.Ordinal))).IsFalse();
    }

    // ── 正向发射路径 ──

    [Test]
    public async Task ValidExternalMapping_DoesNotReportPalorm060()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            SimpleRowSource, "ExternalMappingValid",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.PlainRow","table":"plain_rows","key":"Id",
              "columns":[{"property":"Id","column":"id"},{"property":"Name","column":"name"}]}]}
            """);

        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM090")).IsFalse();
        // 外部模型并入既有发射器：RowFactory 走对象初始化器（未声明工厂），Registry 注册
        string rowFactory = result.GeneratedSources
            .Single(pair => pair.Key.Contains("RowFactory_", StringComparison.Ordinal)).Value;
        await Assert.That(rowFactory).Contains("new global::Models.PlainRow");
        string registry = result.GeneratedSources["PalORM_Registry.g.cs"];
        await Assert.That(registry).Contains("plain_rows");
    }

    [Test]
    public async Task ValidFactoryMapping_EmitsOrdinalBoundMaterialization()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            FactoryRowSource, "ExternalMappingFactoryValid",
            FactoryMapping("Rehydrate"));

        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM090")).IsFalse();
        string rowFactory = result.GeneratedSources
            .Single(pair => pair.Key.Contains("RowFactory_", StringComparison.Ordinal)).Value;
        await Assert.That(rowFactory).Contains("global::Models.FactoryRow.Rehydrate(");
        // 命名实参 + 声明序 ordinal 绑定：id → 0，name → 1
        await Assert.That(rowFactory).Contains("id: r.GetInt64(0)");
        await Assert.That(rowFactory).Contains("name: r.GetString(1)");
    }

    [Test]
    public async Task ValidTenantAwareExternalMapping_DoesNotReportPalorm060()
    {
        GeneratorTestHost.GeneratorResult result = Run(
            """
            namespace Models
            {
                public sealed class TenantRow
                {
                    public long Id { get; set; }
                    public System.Guid TenantId { get; set; }
                }
            }
            """, "TenantValid",
            """
            {"schemaVersion":1,"entities":[{"type":"Models.TenantRow","table":"tenant_rows","key":"Id",
              "tenantAware":true,
              "columns":[{"property":"Id","column":"id"},{"property":"TenantId","column":"tenant_id"}]}]}
            """);

        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM090")).IsFalse();
        string registry = result.GeneratedSources["PalORM_Registry.g.cs"];
        await Assert.That(registry).Contains("EntityFeatures.Tenant");
    }

    // ── 公共夹具 ──

    private const string SimpleRowSource = """
        namespace Models
        {
            public sealed class PlainRow
            {
                public long Id { get; set; }
                public string Name { get; set; } = "";
            }
        }
        """;

    private const string TwoPropertySource = """
        namespace Models
        {
            public sealed class TwoPropRow
            {
                public long Id { get; set; }
                public string Name { get; set; } = "";
            }
        }
        """;

    private const string FactoryRowSource = """
        namespace Models
        {
            public sealed class FactoryRow
            {
                public long Id { get; set; }
                public string Name { get; set; } = "";
                private FactoryRow() { }
                public static FactoryRow Rehydrate(long id, string name)
                    => new() { Id = id, Name = name };
            }
        }
        """;

    private static string FactoryMapping(string factoryMethod) => $$"""
        {"schemaVersion":1,"entities":[{"type":"Models.FactoryRow","table":"factory_rows","key":"Id",
          "factory":"{{factoryMethod}}",
          "columns":[{"property":"Id","column":"id"},{"property":"Name","column":"name"}]}]}
        """;

    private static GeneratorTestHost.GeneratorResult Run(
        string source, string assemblyName, string mapping)
        => GeneratorTestHost.RunGenerator(
            source, assemblyName, null,
            [new TestAdditionalText("a.palorm-mapping.json", mapping)]);

    private static async Task AssertPalorm065(GeneratorTestHost.GeneratorResult result)
        => await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM090"
            && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)).IsTrue();
}
