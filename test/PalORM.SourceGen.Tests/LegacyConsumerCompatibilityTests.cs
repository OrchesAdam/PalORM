namespace PalORM.SourceGen.Tests;

/// <summary>F05（crest.4）：crest.3 → crest.4 消费者升级测试。
/// <para>RMC 是**纯编译期放宽**（`where T : class, new()` → `where T : class`）：
/// crest.3 时代按旧约束书写的泛型包装（自身带 new() 约束再转发调用）必须继续编译。
/// 本用例对该源码形态做一次完整编译并断言零错误，锁定源码兼容面；
/// 不验证运行时行为（放宽不新增任何实例化路径）。</para></summary>
internal sealed class LegacyConsumerCompatibilityTests
{
    private const string Crest3StyleConsumerSource = """
        using PalORM;

        namespace LegacyCrest3Consumer
        {
            public sealed class Row
            {
                public long Id { get; set; }
                public string Name { get; set; } = "";
            }

            // crest.3 时代的典型包装：调用方自己的泛型约束仍收在 class + new()
            public static class LegacyStore
            {
                public static System.Threading.Tasks.ValueTask<T> SaveAsync<T, TProvider>(
                    DataSession<TProvider> session, T entity)
                    where T : class, new()
                    where TProvider : IDbProvider
                    => session.InsertAsync(entity);

                public static T Create<T>() where T : class, new() => new T();
            }
        }
        """;

    [Test]
    public async Task Crest3StyleNewConstrainedConsumer_StillCompiles()
    {
        Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation = GeneratorTestHost.CreateCompilation(
            Crest3StyleConsumerSource, "LegacyCrest3Consumer");
        string errors = GeneratorTestHost.FormatErrors(compilation);
        await Assert.That(errors).IsEmpty();
    }
}
