using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace PalORM.SourceGen;

/// <summary>外部映射声明的模型合成（P4a crest.4）。
/// <para>与注解路径的差异（协议设计使然）：</para>
/// <list type="bullet">
/// <item>不要求公共无参构造——物化经对象初始化器（要求可达 setter）或静态工厂二选一；</item>
/// <item>主键由声明指定（支持继承的约定主键，无需属性级 <c>[Key]</c>）；</item>
/// <item>协议语法不携带 <c>[Converter]/[OwnedJson]/[Computed]</c> 等能力词汇——未知字段由
/// 解析器 PALORM065 拒绝；合成模型经 <see cref="TableModelValidator"/> 断言不含协议无法
/// 表达的已启用能力（F03，显式拒绝而非静默忽略）。</item>
/// </list>
/// <para>失败面一律返回错误消息，由生成器以 PALORM065（Error）呈报，不静默跳过。
/// F01：静态工厂参数↔列在合成期解析为 (参数名, 列 ordinal) 双射并做 CLR 类型/可空性严格
/// 校验；发射器只消费已解析绑定。</para></summary>
internal static class ExternalMappingBuilder
{
    internal sealed record BuildResult(
        EquatableArray<TableModel> Models,
        EquatableArray<string> Errors);

    internal static BuildResult BuildAll(Compilation compilation, ImmutableArray<AdditionalText> files)
    {
        var models = new List<TableModel>();
        var errors = new List<string>();
        var seenTypes = new HashSet<string>(StringComparer.Ordinal);

        foreach (AdditionalText file in files)
        {
            if (!file.Path.EndsWith(".palorm-mapping.json", StringComparison.OrdinalIgnoreCase))
                continue;
            ExternalMappingParseResult parsed = ExternalMappingParser.Parse(file.Path, ReadAllText(file));
            errors.AddRange(parsed.Errors.ToArray());
            foreach (ExternalEntitySpec spec in parsed.Entities)
            {
                if (!seenTypes.Add(spec.TypeName))
                {
                    errors.Add($"{file.Path}: duplicate external mapping for type '{spec.TypeName}'");
                    continue;
                }
                if (TryBuild(compilation, spec, out TableModel? model, out string? error))
                    models.Add(model!);
                else
                    errors.Add($"{file.Path}: {error}");
            }
        }

        return new BuildResult(
            new EquatableArray<TableModel>(models.ToArray()),
            new EquatableArray<string>(errors.ToArray()));
    }

    private static string? ReadAllText(AdditionalText file)
    {
        var text = file.GetText();
        return text?.ToString();
    }

    internal static bool TryBuild(
        Compilation compilation, ExternalEntitySpec spec,
        out TableModel? model, out string? error)
    {
        model = null;
        INamedTypeSymbol? type = compilation.GetTypeByMetadataName(spec.TypeName);
        if (type is null)
        {
            error = $"external mapping type '{spec.TypeName}' was not found in the compilation references";
            return false;
        }
        if (type.TypeKind != TypeKind.Class || type.IsStatic || type.IsAbstract
            || type.IsGenericType || type.ContainingType is not null)
        {
            error = $"external mapping type '{spec.TypeName}' must be a non-generic, non-nested, non-abstract, non-static class";
            return false;
        }

        Dictionary<string, IPropertySymbol> properties = SourceGenerationValidation
            .EnumerateMappedProperties(type)
            .ToDictionary(static p => p.Name, StringComparer.Ordinal);

        if (!properties.TryGetValue(spec.KeyProperty, out IPropertySymbol? keyProperty))
        {
            error = $"key property '{spec.KeyProperty}' was not found on type '{spec.TypeName}' (searched the whole base chain)";
            return false;
        }
        if (keyProperty.GetMethod is null || keyProperty.GetMethod.DeclaredAccessibility != Accessibility.Public)
        {
            error = $"key property '{spec.KeyProperty}' on type '{spec.TypeName}' must have a public getter";
            return false;
        }
        // 镜像注解路径 CanGenerateEntity（ITM-560）：可空值类型主键会生成不编译的精确拆箱分支。
        if (keyProperty.NullableAnnotation == NullableAnnotation.Annotated
            || keyProperty.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
        {
            error = $"key property '{spec.KeyProperty}' on type '{spec.TypeName}' must not be nullable";
            return false;
        }

        IMethodSymbol? factory = null;
        if (spec.FactoryMethod is not null && !TryResolveFactory(type, spec, out factory, out error))
            return false;

        var columns = new List<ColumnModel>(spec.Columns.AsSpan().Length);
        var columnProperties = new List<IPropertySymbol>(spec.Columns.AsSpan().Length);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (ExternalColumnSpec columnSpec in spec.Columns)
        {
            if (!selected.Add(columnSpec.PropertyName))
            {
                error = $"column list for '{spec.TypeName}' repeats property '{columnSpec.PropertyName}'";
                return false;
            }
            if (!properties.TryGetValue(columnSpec.PropertyName, out IPropertySymbol? prop))
            {
                error = $"mapped property '{columnSpec.PropertyName}' was not found on type '{spec.TypeName}' (searched the whole base chain)";
                return false;
            }
            if (prop.GetMethod is null || prop.GetMethod.DeclaredAccessibility != Accessibility.Public)
            {
                error = $"mapped property '{prop.Name}' on type '{spec.TypeName}' must have a public getter";
                return false;
            }
            if (!SourceGenerationValidation.HasValidValueMapping(prop))
            {
                error = $"mapped property '{prop.Name}' on type '{spec.TypeName}' has a value type that is not supported by PalORM";
                return false;
            }
            // 无工厂 = 对象初始化器物化：每个映射属性都需要编译期可达的 setter。
            // 生成代码位于声明程序集，故 internal setter 仅当实体类型同属本编译单元时可达。
            if (factory is null && !HasObjectInitializerSetter(prop, compilation, type))
            {
                error = $"mapped property '{prop.Name}' on type '{spec.TypeName}' needs a public setter "
                    + $"(or an internal setter in the same assembly) for object-initializer materialization; "
                    + $"declare a public static factory in the mapping instead";
                return false;
            }
            columnProperties.Add(prop);
            if (SourceGenerationValidation.HasUnsafeSqlIdentifier(columnSpec.ColumnName))
            {
                error = $"column name '{columnSpec.ColumnName}' for property '{prop.Name}' contains a control character or is empty";
                return false;
            }

            ITypeSymbol providerType = SourceGenerationValidation.UnwrapNullable(prop.Type);
            string? enumClrTypeName = null;
            string? enumParseSwitchBody = null;
            string? enumWriteSwitchBody = null;
            EnumStorageKind enumStorage = EnumStorageKind.None;
            if (TableModel.TryResolveEnumStorage(prop, columnAttr: null, compilation,
                    out ITypeSymbol? enumProviderOverride, out enumClrTypeName,
                    out enumStorage, out enumParseSwitchBody, out enumWriteSwitchBody))
            {
                providerType = enumProviderOverride!;
            }

            columns.Add(new ColumnModel(
                prop.Name, columnSpec.ColumnName,
                prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                providerType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                TableModel.MapToDbType(providerType),
                IsPrimaryKey: string.Equals(prop.Name, keyProperty.Name, StringComparison.Ordinal),
                IsAutoIncrement: false,
                IsNullable: prop.NullableAnnotation == NullableAnnotation.Annotated,
                IsRequired: false,
                IgnoreOnInsert: false,
                IsConcurrencyToken: false,
                IsTimestamp: false,
                ComputedExpression: null,
                IsOwnedJson: false,
                OwnedJsonContextTypeName: null,
                ConverterTypeName: null,
                SensitiveMask: null,
                IsNullabilityUnknown: prop.Type.IsReferenceType
                    && prop.NullableAnnotation == NullableAnnotation.None,
                DefaultValueExpression: null,
                Length: null, Precision: null, Scale: null, TypeName: null,
                EnumStorage: enumStorage,
                EnumClrTypeName: enumClrTypeName,
                EnumParseSwitchBody: enumParseSwitchBody,
                EnumWriteSwitchBody: enumWriteSwitchBody,
                IsTenantColumn: spec.TenantAware
                    && string.Equals(columnSpec.ColumnName, "tenant_id", StringComparison.Ordinal)));
        }

        int keyColumns = columns.Count(static c => c.IsPrimaryKey);
        if (keyColumns != 1)
        {
            error = $"external mapping for '{spec.TypeName}' must map the key property '{spec.KeyProperty}' exactly once (found {keyColumns} key columns)";
            return false;
        }

        // F02：重复数据库列名按不区分大小写拒绝——PG 引号标识符区分大小写而 MySQL 列名
        // 不区分；同一模型内两种方言都安全的唯一形态是不存在近似重复。
        var columnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ColumnModel column in columns)
        {
            if (!columnNames.Add(column.ColumnName))
            {
                error = $"external mapping for '{spec.TypeName}' declares duplicate column name '{column.ColumnName}'";
                return false;
            }
        }

        // F01：静态工厂绑定在合成期解析为 (参数名, 列 ordinal) 双射。
        // 判定口径：参数名忽略大小写恰配一个映射属性（多命中=歧义拒绝）；每列恰被一参数消费；
        // 参数 CLR 类型与可空性必须与属性声明严格一致（生成代码按属性类型选择 reader 表达式）。
        EquatableArray<FactoryParameterBinding>? factoryBindings = null;
        if (factory is not null)
        {
            var bindings = new List<FactoryParameterBinding>(factory.Parameters.Length);
            var assignedOrdinals = new HashSet<int>();
            foreach (IParameterSymbol parameter in factory.Parameters)
            {
                int matchedOrdinal = -1;
                int caseInsensitiveMatches = 0;
                for (int i = 0; i < columns.Count; i++)
                {
                    if (string.Equals(columns[i].PropertyName, parameter.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedOrdinal = i;
                        caseInsensitiveMatches++;
                    }
                }
                if (caseInsensitiveMatches == 0)
                {
                    error = $"static factory '{type.Name}.{factory.Name}' parameter '{parameter.Name}' has no matching mapped property";
                    return false;
                }
                if (caseInsensitiveMatches > 1)
                {
                    error = $"static factory '{type.Name}.{factory.Name}' parameter '{parameter.Name}' matches multiple mapped properties "
                        + "case-insensitively and is ambiguous";
                    return false;
                }
                if (!assignedOrdinals.Add(matchedOrdinal))
                {
                    error = $"static factory '{type.Name}.{factory.Name}' parameter '{parameter.Name}' maps to the same column "
                        + $"as another parameter (duplicate binding to '{columns[matchedOrdinal].PropertyName}')";
                    return false;
                }
                IPropertySymbol boundProperty = columnProperties[matchedOrdinal];
                if (!SymbolEqualityComparer.Default.Equals(parameter.Type, boundProperty.Type)
                    || parameter.NullableAnnotation != boundProperty.NullableAnnotation)
                {
                    error = $"static factory '{type.Name}.{factory.Name}' parameter '{parameter.Name}' type "
                        + $"'{parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}' does not match the "
                        + $"mapped property '{boundProperty.Name}' type "
                        + $"'{boundProperty.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}' (CLR type and nullability must match exactly)";
                    return false;
                }
                bindings.Add(new FactoryParameterBinding(parameter.Name, matchedOrdinal));
            }
            if (bindings.Count != columns.Count)
            {
                error = $"static factory '{type.Name}.{factory.Name}' must accept every mapped property exactly once "
                    + $"(parameters: {bindings.Count}, mapped columns: {columns.Count})";
                return false;
            }
            factoryBindings = new EquatableArray<FactoryParameterBinding>(bindings.ToArray());
        }

        string entityTypeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (SourceGenerationValidation.HasUnsafeSqlIdentifier(spec.TableName))
        {
            error = $"table name '{spec.TableName}' for '{spec.TypeName}' contains a control character or is empty";
            return false;
        }

        model = new TableModel(
            type.ContainingNamespace.ToDisplayString(),
            type.Name,
            entityTypeName,
            PalORMGenerator.CreateGeneratedTypeSuffix(entityTypeName),
            spec.TableName, spec.SoftDelete, spec.TenantAware,
            new EquatableArray<ColumnModel>(columns.ToArray()),
            new EquatableArray<IndexModel>(Array.Empty<IndexModel>()),
            new EquatableArray<ForeignKeyModel>(Array.Empty<ForeignKeyModel>()),
            spec.FactoryMethod, factoryBindings, IsExternalMapping: true);

        // F03：与注解路径共用同一模型校验权威（TableModelValidator）。
        EquatableArray<string> validationErrors = TableModelValidator.Validate(model);
        if (validationErrors.AsSpan().Length > 0)
        {
            error = string.Join("; ", validationErrors.ToArray());
            model = null;
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>对象初始化器物化要求的 setter 可达性：public 恒可达；internal 仅当实体类型
    /// 与本编译单元同程序集（生成代码在编译单元内）。</summary>
    private static bool HasObjectInitializerSetter(
        IPropertySymbol property, Compilation compilation, INamedTypeSymbol entityType)
    {
        if (property.SetMethod is null) return false;
        if (property.SetMethod.DeclaredAccessibility == Accessibility.Public) return true;
        return property.SetMethod.DeclaredAccessibility == Accessibility.Internal
            && SymbolEqualityComparer.Default.Equals(entityType.ContainingAssembly, compilation.Assembly);
    }

    private static bool TryResolveFactory(
        INamedTypeSymbol type, ExternalEntitySpec spec,
        out IMethodSymbol? factory, out string? error)
    {
        factory = null;
        error = null;
        List<IMethodSymbol> candidates = type.GetMembers(spec.FactoryMethod!)
            .OfType<IMethodSymbol>()
            .Where(static m => m.IsStatic
                && !m.IsGenericMethod
                && m.DeclaredAccessibility == Accessibility.Public
                && m.ReturnType is INamedTypeSymbol { TypeKind: TypeKind.Class })
            .ToList();
        if (candidates.Count != 1)
        {
            error = candidates.Count == 0
                ? $"static factory '{spec.FactoryMethod}' declared for '{spec.TypeName}' was not found (requires exactly one public, non-generic static factory method)"
                : $"static factory name '{spec.FactoryMethod}' on '{spec.TypeName}' is ambiguous ({candidates.Count} overloads)";
            return false;
        }
        IMethodSymbol candidate = candidates[0];
        if (!SymbolEqualityComparer.Default.Equals(candidate.ReturnType, type))
        {
            error = $"static factory '{spec.FactoryMethod}' on '{spec.TypeName}' must return '{spec.TypeName}'";
            return false;
        }
        foreach (IParameterSymbol parameter in candidate.Parameters)
        {
            if (parameter.RefKind != RefKind.None)
            {
                error = $"static factory '{spec.FactoryMethod}' parameter '{parameter.Name}' must be by-value";
                return false;
            }
        }
        factory = candidate;
        return true;
    }
}
