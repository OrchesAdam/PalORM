using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace PalORM.SourceGen.Tests;

/// <summary>F06（crest.4）：外部映射声明的 **Roslyn 增量生成证据**。
/// <para>与 MSBuild 增量构建证据分属两层验收：本用例证明生成器内部缓存键正确
/// （JSON 内容变更只重发外部实体产物，编译输入未变时全部复用），
/// MSBuild 层由 <c>scripts/gen-msbuild-incremental-evidence.cs</c> 验证。</para>
/// <para>实现要点：<see cref="GeneratorDriver.ReplaceAdditionalText(AdditionalText, AdditionalText)"/>
/// 是公共 API（Roslyn 4.3+，本仓钉 5.12.0），可在**编译输入不变**的前提下替换映射文件，
/// 从而把"增量粒度"从时间量具里解放出来——断言全部基于输出 SourceText 的对象同一性，
/// 不受机器负载影响（同 RegistryIncrementalCostTests 的口径）。</para></summary>
internal sealed class ExternalMappingIncrementalTests
{
    /// <summary>属性路径实体（独立语法树）——JSON 变更时必须逐产物复用。</summary>
    private const string AttributeEntitySource = """
        using PalORM;

        namespace Models
        {
            [Table("attr_rows")]
            public sealed partial class AttrRow
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
        }
        """;

    /// <summary>外部路径实体（独立语法树）——无任何 PalORM 注解，仅由 JSON 声明映射。</summary>
    private const string ExternalEntitySource = """
        namespace Models
        {
            public sealed class ExtRow
            {
                public long Id { get; set; }
                public string Name { get; set; } = "";
            }
        }
        """;

    private static string Mapping(string table) => $$"""
        {"schemaVersion":1,"entities":[{"type":"Models.ExtRow","table":"{{table}}","key":"Id",
          "columns":[{"property":"Id","column":"id"},{"property":"Name","column":"name"}]}]}
        """;

    [Test]
    public async Task MappingEdit_RepublishesOnlyExternalOutputs_AttributeOutputsReused()
    {
        CSharpCompilation baseCompilation = GeneratorTestHost.CreateCompilation(
            [AttributeEntitySource, ExternalEntitySource], "ExternalIncrementalConsumer");
        var parseOptions = (CSharpParseOptions)baseCompilation.SyntaxTrees.First().Options;
        var mappingV1 = new TestAdditionalText("models.palorm-mapping.json", Mapping("ext_rows_v1"));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new PalORMGenerator().AsSourceGenerator()], [mappingV1], parseOptions: parseOptions);

        // ① 冷跑：外部实体三产物已发射，表名 v1 进入其 Migration
        driver = driver.RunGeneratorsAndUpdateCompilation(baseCompilation, out _, out _);
        Dictionary<string, SourceText> cold = Snapshot(driver);
        string externalMigrationHint = cold.Keys.Single(hint =>
            hint.Contains("ExtRow", StringComparison.Ordinal) && hint.Contains("Migration", StringComparison.Ordinal));
        await Assert.That(cold[externalMigrationHint].ToString().Contains("ext_rows_v1", StringComparison.Ordinal)).IsTrue();
        await Assert.That(cold.Keys.Any(hint => hint.Contains("ExtRow", StringComparison.Ordinal) && hint.Contains("RowFactory", StringComparison.Ordinal))).IsTrue();

        // ② 同输入重跑：全部输出实例复用（增量缓存命中的确定性证据）
        driver = driver.RunGeneratorsAndUpdateCompilation(baseCompilation, out _, out _);
        Dictionary<string, SourceText> unchanged = Snapshot(driver);
        int reused = cold.Count(pair =>
            unchanged.TryGetValue(pair.Key, out SourceText? next) && ReferenceEquals(pair.Value, next));
        await Assert.That(reused).IsEqualTo(cold.Count);

        // ③ 仅替换映射文件（编译输入未变）：外部产物按新内容重发，属性实体产物逐实例复用
        var mappingV2 = new TestAdditionalText("models.palorm-mapping.json", Mapping("ext_rows_v2"));
        driver = driver.ReplaceAdditionalText(mappingV1, mappingV2);
        driver = driver.RunGeneratorsAndUpdateCompilation(baseCompilation, out _, out _);
        Dictionary<string, SourceText> afterEdit = Snapshot(driver);

        SourceText updatedMigration = afterEdit[externalMigrationHint];
        await Assert.That(ReferenceEquals(unchanged[externalMigrationHint], updatedMigration)).IsFalse();
        await Assert.That(updatedMigration.ToString().Contains("ext_rows_v2", StringComparison.Ordinal)).IsTrue();
        await Assert.That(updatedMigration.ToString().Contains("ext_rows_v1", StringComparison.Ordinal)).IsFalse();

        StringComparison ordinal = StringComparison.Ordinal;
        string[] attributeHints = [.. cold.Keys.Where(hint => hint.Contains("AttrRow", ordinal))];
        await Assert.That(attributeHints.Length).IsEqualTo(3); // RowFactory / CommandFactory / Migration
        foreach (string hint in attributeHints)
        {
            await Assert.That(afterEdit.TryGetValue(hint, out SourceText? current)).IsTrue();
            await Assert.That(ReferenceEquals(unchanged[hint], current)).IsTrue();
        }

        // 聚合注册表必然重发，且新表名已进入 TableNames
        await Assert.That(ReferenceEquals(unchanged["PalORM_Registry.g.cs"], afterEdit["PalORM_Registry.g.cs"])).IsFalse();
        await Assert.That(afterEdit["PalORM_Registry.g.cs"].ToString().Contains("ext_rows_v2", StringComparison.Ordinal)).IsTrue();

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"[外部映射增量量具] 冷跑 {cold.Count} 个产物 · 未变化复用 {reused}/{cold.Count} · "
            + $"JSON 变更后属性实体复用 {attributeHints.Length}/{attributeHints.Length}"));
    }

    [Test]
    public async Task MappingEditToInvalid_FailsClosed_AndKeepsAttributeOutputsReused()
    {
        CSharpCompilation baseCompilation = GeneratorTestHost.CreateCompilation(
            [AttributeEntitySource, ExternalEntitySource], "ExternalIncrementalInvalidConsumer");
        var parseOptions = (CSharpParseOptions)baseCompilation.SyntaxTrees.First().Options;
        var mappingV1 = new TestAdditionalText("models.palorm-mapping.json", Mapping("ext_rows_v1"));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new PalORMGenerator().AsSourceGenerator()], [mappingV1], parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(baseCompilation, out _, out _);
        Dictionary<string, SourceText> cold = Snapshot(driver);

        // 编辑为非法 JSON（缺 schemaVersion）：PALORM065 必须随增量重跑重新上报，
        // 外部产物消失（fail-closed），属性实体产物不受连带失效。
        var mappingInvalid = new TestAdditionalText(
            "models.palorm-mapping.json", """{"entities":[]}""");
        driver = driver.ReplaceAdditionalText(mappingV1, mappingInvalid);
        driver = driver.RunGeneratorsAndUpdateCompilation(baseCompilation, out _, out _);
        Dictionary<string, SourceText> afterInvalid = Snapshot(driver);

        await Assert.That(driver.GetRunResult().Diagnostics.Any(d =>
            d.Id == "PALORM065" && d.Severity == DiagnosticSeverity.Error)).IsTrue();
        await Assert.That(afterInvalid.Keys.Any(hint => hint.Contains("ExtRow", StringComparison.Ordinal))).IsFalse();

        StringComparison ordinal = StringComparison.Ordinal;
        foreach (string hint in cold.Keys.Where(k => k.Contains("AttrRow", ordinal)))
        {
            await Assert.That(afterInvalid.TryGetValue(hint, out SourceText? current)).IsTrue();
            await Assert.That(ReferenceEquals(cold[hint], current)).IsTrue();
        }
    }

    private static Dictionary<string, SourceText> Snapshot(GeneratorDriver driver)
        => driver.GetRunResult().Results
            .SelectMany(static result => result.GeneratedSources)
            .ToDictionary(
                static generated => generated.HintName,
                static generated => generated.SourceText,
                StringComparer.Ordinal);
}
