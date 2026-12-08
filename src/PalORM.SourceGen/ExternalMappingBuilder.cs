using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace PalORM.SourceGen;

/// <summary>外部映射声明的模型合成（P4a S-A0.1 Spike）。
/// <para>与注解路径的差异（Spike 最小集）：</para>
/// <list type="bullet">
/// <item>不要求公共无参构造、不要求全部属性可写——显式属性选择之外的类型成员不参与映射；</item>
/// <item>主键由声明指定（支持继承的约定主键，无需属性级 <c>[Key]</c>）；</item>
/// <item>物化可在 <c>ObjectInitializer</c> 与 <c>StaticFactory</c> 之间二选一；</item>
/// <item>不解析 <c>[Converter]/[OwnedJson]/[Computed]</c> 等注解面（声明即全部契约）。</item>
/// </list>
/// <para>失败面一律返回错误消息，由生成器以 PALORM060（Error）呈报，不静默跳过。</para></summary>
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

        IMethodSymbol? factory = null;
        if (spec.FactoryMethod is not null && !TryResolveFactory(type, spec, out factory, out error))
            return false;

        var columns = new List<ColumnModel>(spec.Columns.AsSpan().Length);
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

        EquatableArray<string>? factoryParameters = null;
        if (factory is not null)
        {
            var parameterNames = new List<string>(factory.Parameters.Length);
            foreach (IParameterSymbol parameter in factory.Parameters)
            {
                ExternalColumnSpec? matched = spec.Columns.AsSpan().ToArray()
                    .FirstOrDefault(c => string.Equals(c.PropertyName, parameter.Name, StringComparison.OrdinalIgnoreCase));
                if (matched is null)
                {
                    error = $"static factory '{type.Name}.{factory.Name}' parameter '{parameter.Name}' has no matching mapped property";
                    return false;
                }
                if (!selected.Contains(matched.PropertyName))
                {
                    error = $"static factory parameter '{parameter.Name}' matches unmapped property '{matched.PropertyName}'";
                    return false;
                }
                parameterNames.Add(parameter.Name);
            }
            if (parameterNames.Count != columns.Count)
            {
                error = $"static factory '{type.Name}.{factory.Name}' must accept every mapped property exactly once "
                    + $"(parameters: {parameterNames.Count}, mapped columns: {columns.Count})";
                return false;
            }
            factoryParameters = new EquatableArray<string>(parameterNames.ToArray());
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
            spec.FactoryMethod, factoryParameters);
        error = null;
        return true;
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
