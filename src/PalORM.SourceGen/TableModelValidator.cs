using System;
using System.Collections.Generic;

namespace PalORM.SourceGen;

/// <summary>F03（crest.4）：映射路径共享的 TableModel 校验权威。
/// <para>Attribute Reader（<see cref="TableModel.FromContext"/>）与 External Mapping Reader
/// （<see cref="ExternalMappingBuilder"/>）合成都汇入此处；校验通过才进入既有
/// RowFactory/CommandFactory/Migration/Registry 发射器——消除"生成器自守卫与外部协议校验
/// 各写一套"的漂移面。生成器在发射前对外部模型报告 PALORM065；属性模型失败转 PALORM045
/// 兜底（与分析器规则被抑制时的既有失败面一致）。</para>
/// <para>共享检查（两条路径）：非空列集、恰好一个主键、重复列名（不区分大小写）、
/// <c>tenant_id</c>/<c>deleted_at</c> 结构列存在、工厂绑定自洽。外部路径附加严格检查（F04）：
/// 租户列非空、软删列为可空时间戳、协议无法表达的能力字段必须未启用（F03 显式拒绝）。</para>
/// <para>属性路径的可空性严格口径由分析器诊断承担（PALORM040 允许 [Required] 补偿），
/// 此处不重复——共享权威锁定结构与发射不变量，语义诊断保持单一来源。</para></summary>
internal static class TableModelValidator
{
    /// <summary>返回错误清单；空清单 = 模型可发射。错误消息不含文件/位置前缀，由调用方补充上下文。</summary>
    internal static EquatableArray<string> Validate(TableModel model)
    {
        var errors = new List<string>();

        ColumnModel[] columns = model.Columns.ToArray();
        if (columns.Length == 0)
        {
            errors.Add($"model for '{model.EntityTypeName}' has no mapped columns");
            return new EquatableArray<string>(errors.ToArray());
        }

        // 恰好一个主键：删除/更新按主键定位；零主键生成畸形 SQL，复合主键绑定会静默错位。
        int keyColumns = 0;
        foreach (ColumnModel column in columns)
        {
            if (column.IsPrimaryKey) keyColumns++;
        }
        if (keyColumns != 1)
        {
            errors.Add($"model for '{model.EntityTypeName}' must declare exactly one primary key column (found {keyColumns})");
        }

        // 重复列名（不区分大小写）：PG 引号标识符区分大小写、MySQL 列名不区分——
        // 近似重复在任何方言下都不是安全 DDL。
        var columnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ColumnModel column in columns)
        {
            if (!columnNames.Add(column.ColumnName))
                errors.Add($"model for '{model.EntityTypeName}' declares duplicate column name '{column.ColumnName}'");
        }

        // 租户/软删结构列存在（两路径共享；PALORM018/014 同口径的生成器自守卫）。
        ColumnModel? tenantColumn = FindColumn(columns, "tenant_id");
        if (model.IsTenantAware && tenantColumn is null)
        {
            errors.Add($"tenant-aware model for '{model.EntityTypeName}' must map a column named 'tenant_id'");
        }
        ColumnModel? softDeleteColumn = FindColumn(columns, "deleted_at");
        if (model.IsSoftDelete && softDeleteColumn is null)
        {
            errors.Add($"soft-delete model for '{model.EntityTypeName}' must map a column named 'deleted_at'");
        }

        if (model.IsExternalMapping)
        {
            // F04：外部协议没有 [Required]/注解补偿面，结构要求收敛为 CLR 形状本身。
            if (model.IsTenantAware && tenantColumn is not null
                && (tenantColumn.IsNullable || tenantColumn.IsNullabilityUnknown))
            {
                errors.Add($"tenant-aware external mapping for '{model.EntityTypeName}' requires the 'tenant_id' column "
                    + "to be non-nullable (NULL tenant_id bypasses tenant isolation)");
            }
            if (model.IsSoftDelete && softDeleteColumn is not null
                && (!softDeleteColumn.IsNullable || !IsTimestampClrType(softDeleteColumn.ProviderClrTypeName)))
            {
                errors.Add($"soft-delete external mapping for '{model.EntityTypeName}' requires the 'deleted_at' column "
                    + "to be a nullable System.DateTime or System.DateTimeOffset property");
            }

            // F03：协议语法不表达的已启用能力必须显式拒绝，不得静默忽略。
            foreach (ColumnModel column in columns)
            {
                if (column.IsAutoIncrement)
                    errors.Add($"external mapping for '{model.EntityTypeName}' cannot express auto-increment column '{column.ColumnName}'");
                if (column.IsConcurrencyToken)
                    errors.Add($"external mapping for '{model.EntityTypeName}' cannot express native concurrency token '{column.ColumnName}'");
                if (column.IsTimestamp)
                    errors.Add($"external mapping for '{model.EntityTypeName}' cannot express timestamp column '{column.ColumnName}'");
                if (column.ComputedExpression is not null)
                    errors.Add($"external mapping for '{model.EntityTypeName}' cannot express computed column '{column.ColumnName}'");
                if (column.IsOwnedJson)
                    errors.Add($"external mapping for '{model.EntityTypeName}' cannot express owned-json column '{column.ColumnName}'");
                if (column.ConverterTypeName is not null)
                    errors.Add($"external mapping for '{model.EntityTypeName}' cannot express converter column '{column.ColumnName}'");
                if (column.IgnoreOnInsert)
                    errors.Add($"external mapping for '{model.EntityTypeName}' cannot express ignore-on-insert column '{column.ColumnName}'");
                if (column.DefaultValueExpression is not null)
                    errors.Add($"external mapping for '{model.EntityTypeName}' cannot express default value column '{column.ColumnName}'");
            }
            if (model.Indexes.AsSpan().Length > 0 || model.ForeignKeys.AsSpan().Length > 0)
            {
                errors.Add($"external mapping for '{model.EntityTypeName}' cannot express indexes or foreign keys");
            }
        }

        // 工厂绑定自洽：方法与绑定同现同缺；逐列唯一消费、ordinal 在界内、参数名忽略大小写唯一。
        bool hasFactory = model.FactoryMethodName is not null;
        bool hasBindings = model.FactoryBindings is not null;
        if (hasFactory != hasBindings)
        {
            errors.Add($"model for '{model.EntityTypeName}' must carry factory method name and parameter bindings together");
        }
        else if (hasFactory)
        {
            FactoryParameterBinding[] bindings = model.FactoryBindings!.Value.ToArray();
            if (bindings.Length != columns.Length)
            {
                errors.Add($"model for '{model.EntityTypeName}' factory must bind every mapped column exactly once "
                    + $"(bindings: {bindings.Length}, columns: {columns.Length})");
            }
            var assignedOrdinals = new HashSet<int>();
            var parameterNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FactoryParameterBinding binding in bindings)
            {
                if (binding.ColumnOrdinal < 0 || binding.ColumnOrdinal >= columns.Length)
                    errors.Add($"model for '{model.EntityTypeName}' factory binding '{binding.ParameterName}' has out-of-range column ordinal {binding.ColumnOrdinal}");
                else if (!assignedOrdinals.Add(binding.ColumnOrdinal))
                    errors.Add($"model for '{model.EntityTypeName}' factory binds column ordinal {binding.ColumnOrdinal} more than once");
                if (!parameterNames.Add(binding.ParameterName))
                    errors.Add($"model for '{model.EntityTypeName}' factory repeats parameter '{binding.ParameterName}'");
            }
        }

        return new EquatableArray<string>(errors.ToArray());
    }

    private static ColumnModel? FindColumn(ColumnModel[] columns, string columnName)
    {
        foreach (ColumnModel column in columns)
        {
            if (string.Equals(column.ColumnName, columnName, StringComparison.Ordinal))
                return column;
        }
        return null;
    }

    private static bool IsTimestampClrType(string providerClrTypeName)
        => string.Equals(providerClrTypeName, "global::System.DateTime", StringComparison.Ordinal)
            || string.Equals(providerClrTypeName, "global::System.DateTimeOffset", StringComparison.Ordinal);
}
