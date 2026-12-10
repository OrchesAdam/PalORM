// gen-msbuild-incremental-evidence.cs（#197 P4a crest.4 / F06）
// MSBuild 层增量构建证据——与 Roslyn 层（test/.../ExternalMappingIncrementalTests.cs）分开验收。
// 场景走**包消费**路径（PalORM.Core + PalORM.SourceGen analyzer 从本地 nupkg 还原），验证：
//   ① 冷构建后无变更重建 → CoreCompile 被跳过（diag 日志）且产物 DLL 哈希不变；
//   ② 编辑实体源 → 重建（DLL 哈希变化，新列名进入迁移产物）；
//   ③ 编辑 .palorm-mapping.json（AdditionalFiles 输入）→ 重建（外部实体迁移含新表名）；
//   ④ 映射改非法 → 构建失败且输出 PALORM065（fail-closed 在 MSBuild 层同样成立）。
// 契约：0=通过；1=有 FAIL；2=环境错（仓库根/打包/还原失败）。
// 用法：dotnet run --file scripts/gen-msbuild-incremental-evidence.cs
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

Console.OutputEncoding = new UTF8Encoding(false);
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });
Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });

var repoRoot = FindRepoRoot();
Environment.CurrentDirectory = repoRoot;

var propsText = File.ReadAllText("Directory.Build.props");
var versionMatch = new Regex("<Version>([^<]*)</Version>").Match(propsText);
if (!versionMatch.Success)
{
    Console.Error.WriteLine("FAIL 无法从 Directory.Build.props 读取 Version");
    return 1;
}
var version = versionMatch.Groups[1].Value;
Console.WriteLine($"INFO 包版本 {version}（与 Directory.Build.props 同源）");

var tmp = Path.Combine(Path.GetTempPath(), "msbuild-inc-" + Guid.NewGuid().ToString("N")[..8]);
var failures = 0;
try
{
    var packages = Path.Combine(tmp, "packages");
    var consumerDir = Path.Combine(tmp, "consumer");
    Directory.CreateDirectory(packages);
    Directory.CreateDirectory(consumerDir);

    // ── 打包被测包：Core + SourceGen（analyzer） ──
    foreach (var project in new[] { "Core", "SourceGen" })
    {
        (int code, string stdout, string stderr) = Run(
            $"pack src/PalORM.{project}/PalORM.{project}.csproj -c Release -o \"{packages}\" --nologo", repoRoot);
        if (code != 0)
        {
            Console.Error.WriteLine($"FAIL 打包 {project} 失败：\n{stdout}\n{stderr}");
            return 2;
        }
    }

    // ── 消费工程：属性实体 + 外部映射实体（AdditionalFiles）+ 生成物落盘 ──
    File.WriteAllText(Path.Combine(consumerDir, "Consumer.csproj"), $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>disable</ImplicitUsings>
            <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
            <EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="CrestCreates.PalORM.Core" Version="{version}" />
            <PackageReference Include="CrestCreates.PalORM.SourceGen" Version="{version}"
                              OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
            <AdditionalFiles Include="*.palorm-mapping.json" />
          </ItemGroup>
        </Project>
        """, new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(consumerDir, "NuGet.config"), $"""
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
          <packageSources>
            <clear />
            <add key="local" value="{packages}" />
          </packageSources>
        </configuration>
        """, new UTF8Encoding(false));

    var entityPath = Path.Combine(consumerDir, "AttrRow.cs");
    File.WriteAllText(entityPath, """
        using PalORM;

        namespace Consumer
        {
            [Table("attr_rows")]
            public sealed partial class AttrRow
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
        }

        namespace Consumer
        {
            public sealed class ExtRow
            {
                public long Id { get; set; }
                public string Name { get; set; } = "";
            }
        }
        """, new UTF8Encoding(false));
    var mappingPath = Path.Combine(consumerDir, "models.palorm-mapping.json");
    File.WriteAllText(mappingPath, Mapping("ext_rows_v1"), new UTF8Encoding(false));

    (int code, string stdout, string stderr) restore = Run(
        $"restore \"{consumerDir}/Consumer.csproj\" --configfile \"{consumerDir}/NuGet.config\" --nologo", repoRoot);
    if (restore.code != 0)
    {
        Console.Error.WriteLine($"FAIL 消费者还原失败：\n{restore.stdout}\n{restore.stderr}");
        return 2;
    }

    string dllPath = Path.Combine(consumerDir, "bin", "Release", "net11.0", "Consumer.dll");
    string buildCmd = $"build \"{consumerDir}/Consumer.csproj\" -c Release --no-restore --nologo";

    // ① 冷构建
    if (!Build(buildCmd, out string coldOut, repoRoot, out _)) { failures++; Console.Error.WriteLine(coldOut); }
    string hashCold = Sha256(dllPath);
    int generatedCold = CountGeneratedFiles(consumerDir);
    Evidence($"冷构建：DLL={hashCold[..16]}…，生成物={generatedCold} 个 .g.cs");
    if (generatedCold < 7) { failures++; Console.Error.WriteLine($"FAIL 冷构建生成物不足（期望 ≥7：两实体 ×3 + Registry，实得 {generatedCold}）"); }

    // ② 无变更重建：CoreCompile 跳过 + DLL 哈希不变
    // 注意：走无 shell 的进程调用，不能用 ">" 重定向——diag 输出直接经 stdout 捕获；
    // 强制英文 UI（DOTNET_CLI_UI_LANGUAGE）保证 skip 消息文本可机械匹配（见 Run 助手）。
    (int code, string stdout, string stderr) rebuild = Run($"{buildCmd} -v:diag", repoRoot);
    bool compileSkipped = rebuild.code == 0
        && Regex.IsMatch(rebuild.stdout + rebuild.stderr, "Skipping target \"CoreCompile\"|Target \"CoreCompile\" skipped");
    string hashRebuild = Sha256(dllPath);
    Evidence($"无变更重建：CoreCompile skipped={compileSkipped}，DLL 哈希未变={hashCold == hashRebuild}");
    if (!compileSkipped)
    {
        failures++;
        Console.Error.WriteLine(
            $"FAIL 无变更重建未跳过 CoreCompile——MSBuild 增量失效（exit={rebuild.code}，"
            + $"diag 输出含 CoreCompile={rebuild.stdout.Contains("CoreCompile", StringComparison.Ordinal)}）");
    }
    if (hashCold != hashRebuild) { failures++; Console.Error.WriteLine("FAIL 无变更重建改写了产物 DLL"); }

    // ③ 编辑实体源：必须重建，新列名进入迁移产物
    File.WriteAllText(entityPath, File.ReadAllText(entityPath)
        .Replace("[Column(\"name\")]", "[Column(\"full_name\")]", StringComparison.Ordinal), new UTF8Encoding(false));
    if (!Build(buildCmd, out string editOut, repoRoot, out _)) { failures++; Console.Error.WriteLine(editOut); }
    string hashEdited = Sha256(dllPath);
    bool entityPropagated = GeneratedFilesContain(consumerDir, "full_name");
    Evidence($"实体源编辑：DLL 哈希变化={hashEdited != hashRebuild}，新列名进入产物={entityPropagated}");
    if (hashEdited == hashRebuild) { failures++; Console.Error.WriteLine("FAIL 实体源编辑后 DLL 未变化——重建未发生"); }
    if (!entityPropagated) { failures++; Console.Error.WriteLine("FAIL 编辑后的列名未出现在生成产物中"); }

    // ④ 编辑映射 JSON（AdditionalFiles 输入）：必须重建，新表名进入外部实体迁移
    File.WriteAllText(mappingPath, Mapping("ext_rows_v2"), new UTF8Encoding(false));
    if (!Build(buildCmd, out string mapOut, repoRoot, out _)) { failures++; Console.Error.WriteLine(mapOut); }
    string hashMapped = Sha256(dllPath);
    bool tablePropagated = GeneratedFilesContain(consumerDir, "ext_rows_v2");
    Evidence($"映射 JSON 编辑：DLL 哈希变化={hashMapped != hashEdited}，新表名进入产物={tablePropagated}");
    if (hashMapped == hashEdited) { failures++; Console.Error.WriteLine("FAIL 映射编辑后 DLL 未变化——AdditionalFiles 未进入增量输入集"); }
    if (!tablePropagated) { failures++; Console.Error.WriteLine("FAIL 映射编辑后的表名未出现在生成产物中"); }

    // ⑤ 映射改非法：构建必须失败且输出 PALORM065
    File.WriteAllText(mappingPath, """{"entities":[]}""", new UTF8Encoding(false));
    (int code, string stdout, string stderr) invalid = Run(buildCmd, repoRoot);
    bool failedClosed = invalid.code != 0
        && (invalid.stdout + invalid.stderr).Contains("PALORM065", StringComparison.Ordinal);
    Evidence($"非法映射：构建失败={invalid.code != 0}，PALORM065={failedClosed}");
    if (!failedClosed) { failures++; Console.Error.WriteLine("FAIL 非法映射未触发构建失败/PALORM065"); }

    Console.WriteLine(failures == 0
        ? "PASS MSBuild 增量构建证据：无变更跳过、实体/映射编辑触发重建、非法映射 fail-closed"
        : $"FAIL MSBuild 增量构建证据 {failures} 项失败（临时目录保留：{tmp}）");
    return failures == 0 ? 0 : 1;
}
finally
{
    if (failures == 0)
    {
        try { Directory.Delete(tmp, recursive: true); } catch (IOException) { }
    }
}

static string Mapping(string table) => $$"""
    {"schemaVersion":1,"entities":[{"type":"Consumer.ExtRow","table":"{{table}}","key":"Id",
      "columns":[{"property":"Id","column":"id"},{"property":"Name","column":"name"}]}]}
    """;

static bool Build(string buildCommand, out string combinedOutput, string repoRoot, out int exitCode)
{
    (exitCode, string stdout, string stderr) = Run(buildCommand, repoRoot);
    combinedOutput = stdout + stderr;
    return exitCode == 0;
}

static bool GeneratedFilesContain(string consumerDir, string needle)
{
    foreach (string file in Directory.EnumerateFiles(
        Path.Combine(consumerDir, "obj"), "*.g.cs", SearchOption.AllDirectories))
    {
        if (File.ReadAllText(file).Contains(needle, StringComparison.Ordinal))
            return true;
    }
    return false;
}

static int CountGeneratedFiles(string consumerDir)
    => Directory.Exists(Path.Combine(consumerDir, "obj"))
        ? Directory.EnumerateFiles(Path.Combine(consumerDir, "obj"), "*.g.cs", SearchOption.AllDirectories).Count()
        : 0;

static string Sha256(string path)
    => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

static void Evidence(string message) => Console.WriteLine($"[MSBuild 增量证据] {message}");

static (int code, string stdout, string stderr) Run(string arguments, string workingDirectory)
{
    var psi = new ProcessStartInfo("dotnet", arguments)
    {
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    // 英文 UI：diag 日志的 skip/错误文本不随宿主语言漂移（本脚本按文本判据断言）。
    psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
    using var p = Process.Start(psi)!;
    // 重定向流必须并发排空再 Wait（缓冲写满互等死锁）
    var stdoutTask = p.StandardOutput.ReadToEndAsync();
    var stderrTask = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    return (p.ExitCode, stdoutTask.Result, stderrTask.Result);
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(Environment.CurrentDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "PalORM.slnx")))
            return dir.FullName;
        dir = dir.Parent;
    }
    Console.Error.WriteLine("FAIL 未找到仓库根（PalORM.slnx）——请在仓库内运行");
    Environment.Exit(2);
    return "";
}
