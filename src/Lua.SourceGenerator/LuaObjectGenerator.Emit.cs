using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lua.SourceGenerator;

partial class LuaObjectGenerator
{
    /// <summary>
    /// Checks whether <paramref name="typeSymbol"/> has the <see cref="Lua.LuaObjectAttribute"/>.
    /// This is needed because source-generated implicit conversions and interface
    /// implementations may not exist in the compilation yet at the point the
    /// generator runs.
    /// </summary>
    static bool HasLuaObjectAttribute(ITypeSymbol typeSymbol, SymbolReferences references)
    {
        return typeSymbol is INamedTypeSymbol namedType
            && namedType.GetAttributes().Any(attr =>
                SymbolEqualityComparer.Default.Equals(
                    attr.AttributeClass, references.LuaObjectAttribute));
    }

    static bool IsNullableValueType(ITypeSymbol typeSymbol, out ITypeSymbol underlyingType)
    {
        if (
            typeSymbol is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
                TypeArguments.Length: 1,
            } namedType
        )
        {
            underlyingType = namedType.TypeArguments[0];
            return true;
        }

        underlyingType = typeSymbol;
        return false;
    }

    static bool IsNullable(ITypeSymbol typeSymbol)
    {
        return IsNullableValueType(typeSymbol, out _)
            || typeSymbol
                is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated };
    }

    static string GetLuaValuePrefix(
        ITypeSymbol typeSymbol,
        SymbolReferences references,
        Compilation compilation
    )
    {
        if (SymbolEqualityComparer.Default.Equals(typeSymbol, references.Object))
        {
            return "global::Lua.LuaValue.FromObject(";
        }

        return compilation.ClassifyCommonConversion(typeSymbol, references.LuaUserData).Exists
            || HasLuaObjectAttribute(typeSymbol, references)
            ? "global::Lua.LuaValue.FromUserData("
            : "(";
    }

    static string GetLuaValueExpression(
        string expression,
        ITypeSymbol typeSymbol,
        SymbolReferences references,
        Compilation compilation,
        bool allowNull = false
    )
    {
        if (allowNull || IsNullable(typeSymbol))
        {
            var valueType = IsNullableValueType(typeSymbol, out var underlyingType)
                ? underlyingType
                : typeSymbol;
            // Pattern variables share the enclosing statement's scope, and one statement can
            // convert several nullable values.
            var variable =
                "__value_" + new string(expression.Where(char.IsLetterOrDigit).ToArray());
            var valueExpression =
                $"{GetLuaValuePrefix(valueType, references, compilation)}{variable})";
            return $"{expression} is {{ }} {variable} ? {valueExpression} : global::Lua.LuaValue.Nil";
        }

        return $"{GetLuaValuePrefix(typeSymbol, references, compilation)}{expression})";
    }

    static bool CanAllowNull(ITypeSymbol typeSymbol)
    {
        return typeSymbol.IsReferenceType || IsNullableValueType(typeSymbol, out _);
    }

    static string GetContextArgumentExpression(
        int argumentIndex,
        ITypeSymbol typeSymbol,
        bool allowNull
    )
    {
        var typeName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var argumentTypeName = IsNullableValueType(typeSymbol, out var underlyingType)
            ? underlyingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            : typeName;
        var argumentExpression = $"context.GetArgument<{argumentTypeName}>({argumentIndex})";
        return allowNull || IsNullable(typeSymbol)
            ? $"context.HasArgument({argumentIndex}) ? {argumentExpression} : default({typeName})"
            : argumentExpression;
    }

    static bool TryEmit(
        TypeMetadata typeMetadata,
        CodeBuilder builder,
        SymbolReferences references,
        Compilation compilation,
        in SourceProductionContext context,
        Dictionary<INamedTypeSymbol, TypeMetadata> metaDict,
        TempCollections tempCollections
    )
    {
        try
        {
            var error = false;

            // must be partial
            if (!typeMetadata.IsPartial())
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        DiagnosticDescriptors.MustBePartial,
                        typeMetadata.Syntax.Identifier.GetLocation(),
                        typeMetadata.Symbol.Name
                    )
                );
                error = true;
            }

            // nested is not allowed
            if (typeMetadata.IsNested())
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        DiagnosticDescriptors.NestedNotAllowed,
                        typeMetadata.Syntax.Identifier.GetLocation(),
                        typeMetadata.Symbol.Name
                    )
                );
                error = true;
            }

            if (!ValidateMembers(typeMetadata, compilation, references, context, metaDict))
            {
                error = true;
            }

            if (error)
            {
                return false;
            }

            builder.AppendLine("// <auto-generated />");
            builder.AppendLine("#nullable enable");
            builder.AppendLine(
                "#pragma warning disable CS0612, CS0618 // Wrappers reference user-selected obsolete types and members"
            );
            builder.AppendLine(
                "#pragma warning disable CS1591 // XML documentation is not emitted for generated members"
            );
            builder.AppendLine("#pragma warning disable CS0162 // Unreachable code");
            builder.AppendLine(
                "#pragma warning disable CS0219 // Variable assigned but never used"
            );
            builder.AppendLine(
                "#pragma warning disable CS8600 // Converting null literal or possible null value to non-nullable type."
            );
            builder.AppendLine(
                "#pragma warning disable CS8601 // Possible null reference assignment"
            );
            builder.AppendLine("#pragma warning disable CS8602 // Possible null return");
            builder.AppendLine(
                "#pragma warning disable CS8604 // Possible null reference argument for parameter"
            );
            builder.AppendLine(
                "#pragma warning disable CS8631 // The type cannot be used as type parameter in the generic type or method"
            );
            builder.AppendLine();

            var ns = typeMetadata.Symbol.ContainingNamespace;
            if (!ns.IsGlobalNamespace)
            {
                builder.AppendLine($"namespace {ns}");
                builder.BeginBlock();
            }

            var isInterface = typeMetadata.Symbol.TypeKind == TypeKind.Interface;
            var typeDeclarationKeyword = isInterface
                ? "interface"
                : (
                    typeMetadata.Symbol.IsRecord,
                    typeMetadata.Symbol.IsValueType
                ) switch
                {
                    (true, true) => "record struct",
                    (true, false) => "record",
                    (false, true) => "struct",
                    (false, false) => "class",
                };

            using var _ = builder.BeginBlockScope(
                $"partial {typeDeclarationKeyword} {typeMetadata.TypeName} : global::Lua.ILuaUserData"
            );

            builder.AppendLine("private static class __Cache");
            builder.AppendLine("{");

            var metamethodSet = tempCollections.Metamethods;

            if (
                !TryEmitMethods(
                    typeMetadata,
                    builder,
                    references,
                    compilation,
                    metamethodSet,
                    tempCollections,
                    context
                )
            )
            {
                return false;
            }

            if (
                !TryEmitIndexMetamethod(
                    typeMetadata,
                    builder,
                    references,
                    compilation,
                    context,
                    tempCollections
                )
            )
            {
                return false;
            }

            metamethodSet.Add(LuaObjectMetamethod.Index);

            if (
                !TryEmitNewIndexMetamethod(
                    typeMetadata,
                    builder,
                    references,
                    compilation,
                    context,
                    tempCollections
                )
            )
            {
                return false;
            }

            metamethodSet.Add(LuaObjectMetamethod.NewIndex);

            EmitMetatable(builder, metamethodSet, tempCollections);

            builder.AppendLine("}"); // close __Cache

            var boundMethodCount = GetBoundMethodCount(typeMetadata);
            if (boundMethodCount > 0)
            {
                EmitBoundMethodCache(typeMetadata, boundMethodCount, builder);
            }

            EmitMetatableProperty(typeMetadata, builder);

            // implicit operator (not supported on interfaces)
            if (!isInterface)
            {
                builder.AppendLine(
                    $"public static implicit operator global::Lua.LuaValue({typeMetadata.FullTypeName} value)"
                );
                using (builder.BeginBlockScope())
                {
                    builder.AppendLine("return  global::Lua.LuaValue.FromUserData(value);");
                }
            }

            if (!ns.IsGlobalNamespace)
            {
                builder.EndBlock();
            }

            builder.AppendLine(
                "#pragma warning restore CS0612, CS0618 // Wrappers reference user-selected obsolete types and members"
            );
            builder.AppendLine(
                "#pragma warning restore CS1591 // XML documentation is not emitted for generated members"
            );
            builder.AppendLine("#pragma warning restore CS0162 // Unreachable code");
            builder.AppendLine(
                "#pragma warning restore CS0219 // Variable assigned but never used"
            );
            builder.AppendLine(
                "#pragma warning restore CS8600 // Converting null literal or possible null value to non-nullable type."
            );
            builder.AppendLine(
                "#pragma warning restore CS8601 // Possible null reference assignment"
            );
            builder.AppendLine("#pragma warning restore CS8602 // Possible null return");
            builder.AppendLine(
                "#pragma warning restore CS8604 // Possible null reference argument for parameter"
            );
            builder.AppendLine(
                "#pragma warning restore CS8631 // The type cannot be used as type parameter in the generic type or method"
            );
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static bool ValidateMembers(
        TypeMetadata typeMetadata,
        Compilation compilation,
        SymbolReferences references,
        in SourceProductionContext context,
        Dictionary<INamedTypeSymbol, TypeMetadata> metaDict
    )
    {
        var isValid = true;

        foreach (var property in typeMetadata.Properties)
        {
            if (property.AllowNull && !CanAllowNull(property.Type))
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        DiagnosticDescriptors.InvalidAllowNullType,
                        property.Symbol.Locations.FirstOrDefault(),
                        property.Symbol.Name
                    )
                );

                isValid = false;
                continue;
            }

            var propertyType = IsNullableValueType(property.Type, out var underlyingPropertyType)
                ? underlyingPropertyType
                : property.Type;
            if (SymbolEqualityComparer.Default.Equals(propertyType, references.LuaValue))
        {
            continue;
        }

            if (SymbolEqualityComparer.Default.Equals(propertyType, references.LuaUserData))
            {
                continue;
            }

            if (SymbolEqualityComparer.Default.Equals(propertyType, typeMetadata.Symbol))
            {
                continue;
            }

            if (compilation.ClassifyConversion(propertyType, references.LuaUserData).Exists
                || (propertyType is INamedTypeSymbol namedPropType && metaDict.ContainsKey(namedPropType))
                || HasLuaObjectAttribute(propertyType, references))
            {
                continue;
            }

            var conversion = compilation.ClassifyConversion(propertyType, references.LuaValue);
            if (
                !conversion.Exists
                && (
                    propertyType is not INamedTypeSymbol namedTypeSymbol
                    || (!metaDict.ContainsKey(namedTypeSymbol)
                        && !HasLuaObjectAttribute(propertyType, references))
                )
            )
            {
                // TODO rider is misreporting this diagnostic
                // context.ReportDiagnostic(
                //     Diagnostic.Create(
                //         DiagnosticDescriptors.InvalidPropertyType,
                //         property.Symbol.Locations.FirstOrDefault(),
                //         property.Type.Name
                //     )
                // );

                isValid = false;
            }
        }

        foreach (var method in typeMetadata.Methods)
        {
            if (!method.Symbol.ReturnsVoid && !method.IsConstructor)
            {
                var typeSymbol = method.Symbol.ReturnType;

                if (method.IsAsync)
                {
                    var namedType = (INamedTypeSymbol)typeSymbol;
                    if (namedType.TypeArguments.Length == 0)
                    {
                        goto PARAMETERS;
                    }

                    typeSymbol = namedType.TypeArguments[0];
                }

                                typeSymbol = IsNullableValueType(typeSymbol, out var underlyingReturnType)
                    ? underlyingReturnType
                    : typeSymbol;

                if (SymbolEqualityComparer.Default.Equals(typeSymbol, references.LuaValue))
                {
                    goto PARAMETERS;
                }

                if (SymbolEqualityComparer.Default.Equals(typeSymbol, references.LuaUserData))
                {
                    goto PARAMETERS;
                }

                if (SymbolEqualityComparer.Default.Equals(typeSymbol, typeMetadata.Symbol))
                {
                    goto PARAMETERS;
                }

                if (compilation.ClassifyConversion(typeSymbol, references.LuaUserData).Exists
                    || (typeSymbol is INamedTypeSymbol namedRetType && metaDict.ContainsKey(namedRetType))
                    || HasLuaObjectAttribute(typeSymbol, references))
                {
                    goto PARAMETERS;
                }

                var conversion = compilation.ClassifyConversion(typeSymbol, references.LuaValue);
                if (
                    !conversion.Exists
                    && (
                        typeSymbol is not INamedTypeSymbol namedTypeSymbol
                        || (!metaDict.ContainsKey(namedTypeSymbol)
                            && !HasLuaObjectAttribute(typeSymbol, references))
                    )
                )
                {
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            DiagnosticDescriptors.InvalidReturnType,
                            method.Symbol.Locations.FirstOrDefault(),
                            typeSymbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)
                        )
                    );

                    isValid = false;
                }
            }

            PARAMETERS:
            for (var index = 0; index < method.Symbol.Parameters.Length; index++)
            {
                var parameterSymbol = method.Symbol.Parameters[index];
                var typeSymbol = parameterSymbol.Type;
                if (
                    parameterSymbol.ContainsAttribute(references.AllowNullAttribute)
                    && !CanAllowNull(typeSymbol)
                )
                {
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            DiagnosticDescriptors.InvalidAllowNullType,
                            parameterSymbol.Locations.FirstOrDefault(),
                            parameterSymbol.Name
                        )
                    );

                    isValid = false;
                    continue;
                }

                if (index >= method.FixedParameterCount)
                {
                    continue;
                }

                typeSymbol = IsNullableValueType(typeSymbol, out var underlyingParameterType)
                    ? underlyingParameterType
                    : typeSymbol;

                if (SymbolEqualityComparer.Default.Equals(typeSymbol, references.LuaValue))
                {
                    continue;
                }

                if (SymbolEqualityComparer.Default.Equals(typeSymbol, references.LuaUserData))
                {
                    continue;
                }

                if (SymbolEqualityComparer.Default.Equals(typeSymbol, references.Object))
                {
                    continue;
                }

                if (SymbolEqualityComparer.Default.Equals(typeSymbol, typeMetadata.Symbol))
                {
                    continue;
                }

                if (compilation.ClassifyConversion(typeSymbol, references.LuaUserData).Exists
                    || (typeSymbol is INamedTypeSymbol namedParamType && metaDict.ContainsKey(namedParamType))
                    || HasLuaObjectAttribute(typeSymbol, references))
                {
                    continue;
                }

                var conversion = compilation.ClassifyConversion(typeSymbol, references.LuaValue);
                if (
                    !conversion.Exists
                    && (
                        typeSymbol is not INamedTypeSymbol namedTypeSymbol
                        || (!metaDict.ContainsKey(namedTypeSymbol)
                            && !HasLuaObjectAttribute(typeSymbol, references))
                    )
                )
                {
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            DiagnosticDescriptors.InvalidParameterType,
                            parameterSymbol.Locations.FirstOrDefault(),
                            typeSymbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)
                        )
                    );

                    isValid = false;
                }
            }
        }

        return isValid;
    }

    static MethodMetadata? GetMetamethod(TypeMetadata typeMetadata, LuaObjectMetamethod metamethod)
    {
        return typeMetadata.Methods.FirstOrDefault(x =>
            x.HasMetamethodAttribute && x.Metamethod == metamethod
        );
    }

    static IParameterSymbol? GetContextArgumentParameter(
        MethodMetadata methodMetadata,
        int contextArgumentIndex
    )
    {
        var luaArgumentIndex = methodMetadata.IsStatic ? 0 : 1;
        for (
            var parameterIndex = 0;
            parameterIndex < methodMetadata.FixedParameterCount;
            parameterIndex++
        )
        {
            var parameter = methodMetadata.Symbol.Parameters[parameterIndex];
            if (parameter.RefKind == RefKind.Out)
            {
                continue;
            }
            if (luaArgumentIndex == contextArgumentIndex)
            {
                return parameter;
            }
            luaArgumentIndex++;
        }

        // Variadic arguments are not a single typed key to preload for __index/__newindex.
        return null;
    }

    static bool IsPreloadableArgumentType(
        ITypeSymbol? typeSymbol,
        bool allowNull,
        SymbolReferences references
    )
    {
        return typeSymbol != null
            && !allowNull
            && !IsNullable(typeSymbol)
            && !SymbolEqualityComparer.Default.Equals(typeSymbol, references.LuaValue);
    }

    static void EmitLuaValueCompatibilityCheck(
        CodeBuilder builder,
        string luaValueExpression,
        ITypeSymbol? typeSymbol,
        bool allowNull,
        SymbolReferences references
    )
    {
        if (
            typeSymbol == null
            || SymbolEqualityComparer.Default.Equals(typeSymbol, references.LuaValue)
        )
        {
            builder.Append("true", false);
            return;
        }

        if (IsNullableValueType(typeSymbol, out var underlyingType))
        {
            builder.Append(
                $"{luaValueExpression}.Type is global::Lua.LuaValueType.Nil || {luaValueExpression}.TryRead<{underlyingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>(out _)",
                false
            );
            return;
        }

        if (allowNull || IsNullable(typeSymbol))
        {
            builder.Append($"{luaValueExpression}.Type is global::Lua.LuaValueType.Nil || ", false);
        }

        builder.Append(
            $"{luaValueExpression}.TryRead<{typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>(out _)",
            false
        );
    }

    static bool TryEmitIndexMetamethod(
        TypeMetadata typeMetadata,
        CodeBuilder builder,
        SymbolReferences references,
        Compilation compilation,
        in SourceProductionContext context,
        TempCollections tempCollections
    )
    {
        var customMetamethod = GetMetamethod(typeMetadata, LuaObjectMetamethod.Index);
        var customKeyParameter =
            customMetamethod == null ? null : GetContextArgumentParameter(customMetamethod, 1);
        var customKeyType = customKeyParameter?.Type;
        var customKeyAllowsNull =
            customKeyParameter?.ContainsAttribute(references.AllowNullAttribute) == true;
        var customHandlesStringKey =
            customMetamethod != null
            && !customKeyAllowsNull
            && customKeyType != null
            && !IsNullable(customKeyType)
            && SymbolEqualityComparer.Default.Equals(customKeyType, references.String);

        builder.AppendLine(
            @"internal static readonly global::Lua.LuaFunction __metamethod_index = new global::Lua.LuaFunction(""index"", (context, ct) =>"
        );

        using (builder.BeginBlockScope())
        {
            builder.AppendLine(
                $"var userData = context.GetArgument<{typeMetadata.FullTypeName}>(0);"
            );
            builder.AppendLine("var key = context.GetArgument(1);");
            builder.AppendLine("if (key.TryRead<string>(out var stringKey))");
            using (builder.BeginBlockScope())
            {
                foreach (var propertyMetadata in typeMetadata.Properties)
                {
                    if (propertyMetadata.IsWriteOnly)
                    {
                        tempCollections.InvalidMemberNames.Add(propertyMetadata.LuaMemberName);
                        continue;
                    }

                    var propertyExpression = propertyMetadata.IsStatic
                        ? $"{typeMetadata.FullTypeName}.{propertyMetadata.Symbol.Name}"
                        : $"userData.{propertyMetadata.Symbol.Name}";
                    var conversionExpression = GetLuaValueExpression(
                        propertyExpression,
                        propertyMetadata.Type,
                        references,
                        compilation,
                        propertyMetadata.AllowNull
                    );
                    builder.AppendLine(
                        @$"if (stringKey == ""{propertyMetadata.LuaMemberName}"") return new global::System.Threading.Tasks.ValueTask<int>(context.Return({conversionExpression}));"
                    );
                }

                var boundMethodIndex = 0;
                foreach (
                    var methodMetadata in typeMetadata.Methods.Where(x => x.HasMemberAttribute)
                )
                {
                    var function =
                        methodMetadata.IsStatic || !typeMetadata.BindInstanceMethods
                            ? $"__function_{methodMetadata.LuaMemberName}"
                            : $"userData.__GetBoundMethod({boundMethodIndex++}, \"{methodMetadata.LuaMemberName}\", __function_{methodMetadata.LuaMemberName})";
                    builder.AppendLine(
                        @$"if (stringKey == ""{methodMetadata.LuaMemberName}"") return new global::System.Threading.Tasks.ValueTask<int>(context.Return(new global::Lua.LuaValue({function})));"
                    );
                }

                if (tempCollections.InvalidMemberNames.Count > 0)
                {
                    builder.Append("if (stringKey is ", false);
                    for (var index = 0; index < tempCollections.InvalidMemberNames.Count; index++)
                    {
                        var name = tempCollections.InvalidMemberNames[index];
                        builder.Append("\"", false);
                        builder.Append(name, false);
                        builder.Append("\"", false);
                        if (index < tempCollections.InvalidMemberNames.Count - 1)
                        {
                            builder.Append(" or ", false);
                        }
                    }

                    builder.AppendLine(")", false);
                    using (builder.BeginIndentScope())
                    {
                        builder.AppendLine(
                            @"throw new global::Lua.LuaRuntimeException(context.State, $""'{stringKey}' cannot be read."");"
                        );
                    }

                    tempCollections.InvalidMemberNames.Clear();
                }

                if (customMetamethod == null)
                {
                    builder.AppendLine(
                        "return new global::System.Threading.Tasks.ValueTask<int>(context.Return(global::Lua.LuaValue.Nil));"
                    );
                }
                else if (customHandlesStringKey)
                {
                    using (builder.BeginBlockScope())
                    {
                        EmitMethodFunctionBody(
                            typeMetadata,
                            customMetamethod,
                            builder,
                            references,
                            compilation,
                            new Dictionary<int, string> { [1] = "stringKey" },
                            "userData"
                        );
                    }
                }
            }

            if (customMetamethod != null && !customHandlesStringKey)
            {
                if (IsPreloadableArgumentType(customKeyType, customKeyAllowsNull, references))
                {
                    builder.Append(@"if (key.TryRead<");
                    builder.Append(
                        customKeyType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        false
                    );
                    builder.AppendLine(@">(out var arg1))", false);
                    using (builder.BeginBlockScope())
                    {
                        EmitMethodFunctionBody(
                            typeMetadata,
                            customMetamethod,
                            builder,
                            references,
                            compilation,
                            new Dictionary<int, string> { [1] = "arg1" },
                            "userData"
                        );
                    }
                }
                else
                {
                    builder.Append("if (");
                    EmitLuaValueCompatibilityCheck(
                        builder,
                        "key",
                        customKeyType,
                        customKeyAllowsNull,
                        references
                    );
                    builder.AppendLine(")", false);
                    using (builder.BeginBlockScope())
                    {
                        EmitMethodFunctionBody(
                            typeMetadata,
                            customMetamethod,
                            builder,
                            references,
                            compilation,
                            existingUserDataVariable: "userData"
                        );
                    }
                }
            }

            builder.AppendLine(
                "return new global::System.Threading.Tasks.ValueTask<int>(context.Return(global::Lua.LuaValue.Nil));"
            );
        }

        builder.AppendLine(");");

        return true;
    }

    static bool TryEmitNewIndexMetamethod(
        TypeMetadata typeMetadata,
        CodeBuilder builder,
        SymbolReferences references,
        Compilation compilation,
        in SourceProductionContext context,
        TempCollections tempCollections
    )
    {
        var customMetamethod = GetMetamethod(typeMetadata, LuaObjectMetamethod.NewIndex);
        var customKeyParameter =
            customMetamethod == null ? null : GetContextArgumentParameter(customMetamethod, 1);
        var customKeyType = customKeyParameter?.Type;
        var customKeyAllowsNull =
            customKeyParameter?.ContainsAttribute(references.AllowNullAttribute) == true;
        var customHandlesStringKey =
            customMetamethod != null
            && !customKeyAllowsNull
            && customKeyType != null
            && !IsNullable(customKeyType)
            && SymbolEqualityComparer.Default.Equals(customKeyType, references.String);

        builder.AppendLine(
            @"internal static readonly global::Lua.LuaFunction __metamethod_newindex = new global::Lua.LuaFunction(""newindex"", (context, ct) =>"
        );

        using (builder.BeginBlockScope())
        {
            builder.AppendLine(
                $"var userData = context.GetArgument<{typeMetadata.FullTypeName}>(0);"
            );
            builder.AppendLine("var key = context.GetArgument(1);");
            builder.AppendLine("if (key.TryRead<string>(out var stringKey))");
            using (builder.BeginBlockScope())
            {
                foreach (var propertyMetadata in typeMetadata.Properties)
                {
                    // Struct property setters operate on a copy and are silently lost.
                    // For safety, treat all value-type properties as read-only for newindex.
                    if (propertyMetadata.IsReadOnly || typeMetadata.Symbol.IsValueType)
                    {
                        tempCollections.InvalidMemberNames.Add(propertyMetadata.LuaMemberName);
                        continue;
                    }

                    builder.AppendLine(@$"if (stringKey == ""{propertyMetadata.LuaMemberName}"")");
                    using (builder.BeginBlockScope())
                    {
                        if (propertyMetadata.IsStatic)
                        {
                            if (
                                SymbolEqualityComparer.Default.Equals(
                                    propertyMetadata.Type,
                                    references.LuaValue
                                )
                            )
                            {
                                builder.AppendLine(
                                    $"{typeMetadata.FullTypeName}.{propertyMetadata.Symbol.Name} = context.GetArgument(2);"
                                );
                            }
                            else
                            {
                                builder.AppendLine(
                                    $"{typeMetadata.FullTypeName}.{propertyMetadata.Symbol.Name} = {GetContextArgumentExpression(2, propertyMetadata.Type, propertyMetadata.AllowNull)};"
                                );
                            }

                            builder.AppendLine(
                                "return new global::System.Threading.Tasks.ValueTask<int>(context.Return());"
                            );
                        }
                        else
                        {
                            if (
                                SymbolEqualityComparer.Default.Equals(
                                    propertyMetadata.Type,
                                    references.LuaValue
                                )
                            )
                            {
                                builder.AppendLine(
                                    $"userData.{propertyMetadata.Symbol.Name} = context.GetArgument(2);"
                                );
                            }
                            else
                            {
                                builder.AppendLine(
                                    $"userData.{propertyMetadata.Symbol.Name} = {GetContextArgumentExpression(2, propertyMetadata.Type, propertyMetadata.AllowNull)};"
                                );
                            }

                            builder.AppendLine(
                                "return new global::System.Threading.Tasks.ValueTask<int>(context.Return());"
                            );
                        }
                    }
                }

                foreach (
                    var methodMetadata in typeMetadata.Methods.Where(x => x.HasMemberAttribute)
                )
                {
                    tempCollections.InvalidMemberNames.Add(methodMetadata.LuaMemberName);
                }

                if (tempCollections.InvalidMemberNames.Count > 0)
                {
                    builder.Append("if (stringKey is ");
                    for (var index = 0; index < tempCollections.InvalidMemberNames.Count; index++)
                    {
                        var name = tempCollections.InvalidMemberNames[index];
                        builder.Append("\"", false);
                        builder.Append(name, false);
                        builder.Append("\"", false);
                        if (index < tempCollections.InvalidMemberNames.Count - 1)
                        {
                            builder.Append(" or ", false);
                        }
                    }

                    builder.AppendLine(")");
                    using (builder.BeginBlockScope())
                    {
                        builder.AppendLine(
                            @"throw new global::Lua.LuaRuntimeException(context.State, $""'{stringKey}' cannot overwrite."");"
                        );
                    }

                    tempCollections.InvalidMemberNames.Clear();
                }

                if (customMetamethod == null)
                {
                    builder.AppendLine(
                        @"throw new global::Lua.LuaRuntimeException(context.State, $""'{stringKey}' not found."");"
                    );
                }
                else if (customHandlesStringKey)
                {
                    using (builder.BeginBlockScope())
                    {
                        EmitMethodFunctionBody(
                            typeMetadata,
                            customMetamethod,
                            builder,
                            references,
                            compilation,
                            new Dictionary<int, string> { [1] = "stringKey" },
                            "userData"
                        );
                    }
                }
            }

            if (customMetamethod != null && !customHandlesStringKey)
            {
                if (IsPreloadableArgumentType(customKeyType, customKeyAllowsNull, references))
                {
                    builder.Append(@"if (key.TryRead<");
                    builder.Append(
                        customKeyType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        false
                    );
                    builder.AppendLine(@">(out var arg1))", false);
                    using (builder.BeginBlockScope())
                    {
                        EmitMethodFunctionBody(
                            typeMetadata,
                            customMetamethod,
                            builder,
                            references,
                            compilation,
                            new Dictionary<int, string> { [1] = "arg1" },
                            "userData"
                        );
                    }
                }
                else
                {
                    builder.Append("if (");
                    EmitLuaValueCompatibilityCheck(
                        builder,
                        "key",
                        customKeyType,
                        customKeyAllowsNull,
                        references
                    );
                    builder.AppendLine(")", false);
                    using (builder.BeginBlockScope())
                    {
                        EmitMethodFunctionBody(
                            typeMetadata,
                            customMetamethod,
                            builder,
                            references,
                            compilation,
                            existingUserDataVariable: "userData"
                        );
                    }
                }
            }

            builder.AppendLine(
                @"throw new global::Lua.LuaRuntimeException(context.State, $""'{key}' not found."");"
            );
        }

        builder.AppendLine(");");

        return true;
    }

    static bool TryEmitMethods(
        TypeMetadata typeMetadata,
        CodeBuilder builder,
        SymbolReferences references,
        Compilation compilation,
        HashSet<LuaObjectMetamethod> metamethodSet,
        TempCollections tempCollections,
        in SourceProductionContext context
    )
    {
        builder.AppendLine();

        foreach (var methodMetadata in typeMetadata.Methods)
        {
            string? functionName = null;

            if (methodMetadata.HasMemberAttribute)
            {
                functionName = $"__function_{methodMetadata.LuaMemberName}";
                EmitMethodFunction(
                    functionName,
                    methodMetadata.LuaMemberName,
                    typeMetadata,
                    methodMetadata,
                    builder,
                    references,
                    compilation,
                    bindTarget: typeMetadata.BindInstanceMethods && !methodMetadata.IsStatic
                );
            }

            if (methodMetadata.HasMetamethodAttribute)
            {
                var metaMethodName = methodMetadata.Metamethod.ToString().ToLower();
                if (!metamethodSet.Add(methodMetadata.Metamethod))
                {
                    // If the duplicate is an auto-detected operator, silently skip
                    // it — explicit [LuaMetamethod] takes precedence.
                    if (methodMetadata.IsAutoDetectedOperator)
                        continue;

                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            DiagnosticDescriptors.DuplicateMetamethod,
                            methodMetadata.Symbol.Locations.FirstOrDefault(),
                            typeMetadata.TypeName,
                            metaMethodName
                        )
                    );

                    continue;
                }

                if (
                    functionName == null
                    || (typeMetadata.BindInstanceMethods && !methodMetadata.IsStatic)
                )
                {
                    if (
                        methodMetadata.Metamethod
                        is not LuaObjectMetamethod.Index
                            and not LuaObjectMetamethod.NewIndex
                    )
                    {
                        var directName = $"__metamethod_{metaMethodName}";
                        EmitMethodFunction(
                            directName,
                            metaMethodName,
                            typeMetadata,
                            methodMetadata,
                            builder,
                            references,
                            compilation
                        );
                        tempCollections.MetamethodFunctions[methodMetadata.Metamethod] = directName;
                    }
                }
                else if (
                    methodMetadata.Metamethod
                    is not LuaObjectMetamethod.Index
                        and not LuaObjectMetamethod.NewIndex
                )
                {
                    tempCollections.MetamethodFunctions[methodMetadata.Metamethod] = functionName;
                }
            }
        }

        return true;
    }

    static int GetBoundMethodCount(TypeMetadata typeMetadata)
    {
        return typeMetadata.BindInstanceMethods
            ? typeMetadata.Methods.Count(x => x.HasMemberAttribute && !x.IsStatic)
            : 0;
    }

    static void EmitBoundMethodCache(
        TypeMetadata typeMetadata,
        int methodCount,
        CodeBuilder builder
    )
    {
        const string funcType =
            "global::System.Func<global::Lua.LuaFunctionExecutionContext, global::System.Threading.CancellationToken, global::System.Threading.Tasks.ValueTask<int>>";
        var closureType = $"global::Lua.Runtime.BoundClosure<{typeMetadata.FullTypeName}>";

        if (typeMetadata.Symbol.IsValueType)
        {
            // Every access works on a copy, so there is no instance to cache closures on.
            builder.AppendLine(
                $"internal {closureType} __GetBoundMethod(int index, string name, {funcType} func) => new {closureType}(name, this, func);"
            );
            return;
        }

        // A field would take part in record equality, and interfaces cannot have one.
        var usesTable =
            typeMetadata.Symbol.IsRecord || typeMetadata.Symbol.TypeKind == TypeKind.Interface;
        if (usesTable)
        {
            builder.AppendLine(
                $"private static readonly global::System.Runtime.CompilerServices.ConditionalWeakTable<{typeMetadata.FullTypeName}, {closureType}?[]> __boundMethods = new();"
            );
        }
        else
        {
            builder.AppendLine($"private {closureType}?[]? __boundMethods;");
        }

        builder.AppendLine(
            $"private {closureType} __GetBoundMethod(int index, string name, {funcType} func)"
        );
        using (builder.BeginBlockScope())
        {
            if (usesTable)
            {
                builder.AppendLine(
                    $"var methods = __boundMethods.GetValue(this, static _ => new {closureType}?[{methodCount}]);"
                );
            }
            else
            {
                builder.AppendLine(
                    "var methods = global::System.Threading.Volatile.Read(ref __boundMethods);"
                );
                builder.AppendLine("if (methods == null)");
                using (builder.BeginBlockScope())
                {
                    builder.AppendLine($"methods = new {closureType}?[{methodCount}];");
                    builder.AppendLine(
                        "methods = global::System.Threading.Interlocked.CompareExchange(ref __boundMethods, methods, null) ?? methods;"
                    );
                }
            }
            builder.AppendLine(
                "var function = global::System.Threading.Volatile.Read(ref methods[index]);"
            );
            builder.AppendLine("if (function != null) return function;");
            builder.AppendLine($"function = new {closureType}(name, this, func);");
            builder.AppendLine(
                "return global::System.Threading.Interlocked.CompareExchange(ref methods[index], function, null) ?? function;"
            );
        }
    }

    static void EmitMethodFunction(
        string functionName,
        string chunkName,
        TypeMetadata typeMetadata,
        MethodMetadata methodMetadata,
        CodeBuilder builder,
        SymbolReferences references,
        Compilation compilation,
        bool bindTarget = false
    )
    {
        if (bindTarget)
        {
            builder.AppendLine(
                $"static readonly global::System.Func<global::Lua.LuaFunctionExecutionContext, global::System.Threading.CancellationToken, global::System.Threading.Tasks.ValueTask<int>> {functionName} = static {(methodMetadata.IsAsync ? "async" : "")} (context, ct) =>"
            );
        }
        else
        {
            builder.AppendLine(
                $@"internal static readonly global::Lua.LuaFunction {functionName} = new global::Lua.LuaFunction(""{chunkName}"", {(methodMetadata.IsAsync ? "async" : "")} (context, ct) =>"
            );
        }

        using (builder.BeginBlockScope())
        {
            if (bindTarget)
            {
                builder.AppendLine(
                    $"var userData = ((global::Lua.Runtime.BoundClosure<{typeMetadata.FullTypeName}>)context.State.GetCurrentFrame().Function).Target;"
                );
            }
            EmitMethodFunctionBody(
                typeMetadata,
                methodMetadata,
                builder,
                references,
                compilation,
                existingUserDataVariable: bindTarget ? "userData" : null,
                boundTarget: bindTarget
            );
        }

        builder.AppendLine(bindTarget ? ";" : ");");
        builder.AppendLine();
    }

    static void EmitMethodFunctionBody(
        TypeMetadata typeMetadata,
        MethodMetadata methodMetadata,
        CodeBuilder builder,
        SymbolReferences references,
        Compilation compilation,
        IReadOnlyDictionary<int, string>? preloadedArguments = null,
        string? existingUserDataVariable = null,
        bool boundTarget = false
    )
    {
        var index = 0;
        var luaArgumentIndex = 0;
        var callArguments = new List<string>();
        var extraReturnValues = new List<string>();
        var userDataVariable = existingUserDataVariable ?? "userData";

        if (!methodMetadata.IsStatic && !boundTarget)
        {
            if (existingUserDataVariable == null)
            {
                builder.AppendLine(
                    $"var {userDataVariable} = context.GetArgument<{typeMetadata.FullTypeName}>(0);"
                );
            }

            index++;
            luaArgumentIndex++;
        }

        for (var i = 0; i < methodMetadata.FixedParameterCount; i++)
        {
            var parameter = methodMetadata.Symbol.Parameters[i];
            var parameterType = parameter.Type;
            var parameterTypeName = parameterType.ToDisplayString(
                SymbolDisplayFormat.FullyQualifiedFormat
            );
            var variableName = $"arg{index}";
            var isParameterLuaValue = SymbolEqualityComparer.Default.Equals(
                parameterType,
                references.LuaValue
            );

            var allowNull = parameter.ContainsAttribute(references.AllowNullAttribute);

            if (parameter.RefKind == RefKind.Out)
            {
                builder.AppendLine($"{parameterTypeName} {variableName};");
                callArguments.Add($"out {variableName}");
                extraReturnValues.Add(
                    GetLuaValueExpression(
                        variableName,
                        parameterType,
                        references,
                        compilation,
                        allowNull
                    )
                );
                index++;
                continue;
            }

            if (
                preloadedArguments != null
                && preloadedArguments.TryGetValue(luaArgumentIndex, out var preloadedArgumentName)
            )
            {
                if (parameter.RefKind == RefKind.Ref)
                {
                    callArguments.Add($"ref {preloadedArgumentName}");
                    extraReturnValues.Add(
                        GetLuaValueExpression(
                            preloadedArgumentName,
                            parameterType,
                            references,
                            compilation,
                            allowNull
                        )
                    );
                }
                else
                {
                    callArguments.Add(preloadedArgumentName);
                }

                index++;
                luaArgumentIndex++;
                continue;
            }

            if (parameter.HasExplicitDefaultValue)
            {
                var syntax = (ParameterSyntax)parameter.DeclaringSyntaxReferences[0].GetSyntax();

                if (isParameterLuaValue)
                {
                    builder.AppendLine(
                        $"var {variableName} = context.HasArgument({luaArgumentIndex}) ? context.GetArgument({luaArgumentIndex}) : {syntax.Default!.Value.ToFullString()};"
                    );
                }
                else if (allowNull || IsNullable(parameterType))
                {
                    builder.AppendLine(
                        $"var {variableName} = context.ArgumentCount > {luaArgumentIndex} ? {GetContextArgumentExpression(luaArgumentIndex, parameterType, allowNull)} : {syntax.Default!.Value.ToFullString()};"
                    );
                }
                else
                {
                    builder.AppendLine(
                        $"var {variableName} = context.HasArgument({luaArgumentIndex}) ? {GetContextArgumentExpression(luaArgumentIndex, parameterType, allowNull)} : {syntax.Default!.Value.ToFullString()};"
                    );
                }
            }
            else
            {
                if (isParameterLuaValue)
                {
                    builder.AppendLine(
                        $"var {variableName} = context.GetArgument({luaArgumentIndex});"
                    );
                }
                else
                {
                    builder.AppendLine(
                        $"var {variableName} = {GetContextArgumentExpression(luaArgumentIndex, parameterType, allowNull)};"
                    );
                }
            }

            if (parameter.RefKind == RefKind.Ref)
            {
                callArguments.Add($"ref {variableName}");
                extraReturnValues.Add(
                    GetLuaValueExpression(
                        variableName,
                        parameterType,
                        references,
                        compilation,
                        allowNull
                    )
                );
            }
            else
            {
                callArguments.Add(variableName);
            }

            index++;
            luaArgumentIndex++;
        }

        if (methodMetadata.HasParamsLikeParameter)
        {
            var arguments = methodMetadata.ParamsAsMemory
                ? "context.ArgumentsMemory"
                : "context.Arguments";
            // Out parameters consume no Lua arguments; an instance receiver consumes one.
            // Missing optional fixed arguments still leave a valid, empty variadic view.
            callArguments.Add(
                luaArgumentIndex == 0
                    ? arguments
                    : $"{arguments}.Slice(global::System.Math.Min(context.ArgumentCount, {luaArgumentIndex}))"
            );
        }

        if (methodMetadata.HasCancellationTokenParameter)
        {
            callArguments.Add("ct");
        }

        if (methodMetadata.HasReturnValue)
        {
            builder.Append("var result = ");
        }

        if (methodMetadata.IsAsync)
        {
            builder.Append("await ", !methodMetadata.HasReturnValue);
        }

        if (methodMetadata.IsStatic)
        {
            if (methodMetadata.Symbol.MethodKind == MethodKind.UserDefinedOperator
                && TryEmitOperatorCall(methodMetadata, builder, callArguments))
            {
                // Operator expression already emitted by TryEmitOperatorCall.
                builder.AppendLine(";", false);
            }
            else
            {
                var invokeExpression =
                    methodMetadata.Symbol.MethodKind == MethodKind.Constructor
                        ? $"new {typeMetadata.FullTypeName}"
                        : $"{typeMetadata.FullTypeName}.{methodMetadata.Symbol.Name}";
                builder.Append(
                    $"{invokeExpression}(",
                    !(methodMetadata.HasReturnValue || methodMetadata.IsAsync)
                );
                builder.Append(string.Join(",", callArguments), false);

                builder.AppendLine(");", false);
            }
        }
        else
        {
            builder.Append(
                $"{userDataVariable}.{methodMetadata.Symbol.Name}(",
                !(methodMetadata.HasReturnValue || methodMetadata.IsAsync)
            );
            builder.Append(string.Join(",", callArguments), false);

            builder.AppendLine(");", false);
        }

        var returnValueExpressions = new List<string>();
        if (methodMetadata.HasReturnValue)
        {
            var returnType = methodMetadata.IsConstructor
                ? methodMetadata.Symbol.ContainingType!
                : methodMetadata.Symbol.ReturnType;
            if (methodMetadata.IsAsync)
            {
                var namedType = (INamedTypeSymbol)returnType;
                if (namedType.TypeArguments.Length == 1)
                {
                    returnType = namedType.TypeArguments[0];
                }
            }

            returnValueExpressions.Add(
                GetLuaValueExpression("result", returnType, references, compilation)
            );
        }

        returnValueExpressions.AddRange(extraReturnValues);

        switch (returnValueExpressions.Count)
        {
            case 0:
                builder.AppendLine(
                    methodMetadata.IsAsync
                        ? "return context.Return();"
                        : "return new global::System.Threading.Tasks.ValueTask<int>(context.Return());"
                );
                break;
            case 1:
                builder.AppendLine(
                    methodMetadata.IsAsync
                        ? $"return context.Return({returnValueExpressions[0]});"
                        : $"return new global::System.Threading.Tasks.ValueTask<int>(context.Return({returnValueExpressions[0]}));"
                );
                break;
            case 2:
                builder.AppendLine(
                    methodMetadata.IsAsync
                        ? $"return context.Return({returnValueExpressions[0]}, {returnValueExpressions[1]});"
                        : $"return new global::System.Threading.Tasks.ValueTask<int>(context.Return({returnValueExpressions[0]}, {returnValueExpressions[1]}));"
                );
                break;
            case 3:
                builder.AppendLine(
                    methodMetadata.IsAsync
                        ? $"return context.Return({returnValueExpressions[0]}, {returnValueExpressions[1]}, {returnValueExpressions[2]});"
                        : $"return new global::System.Threading.Tasks.ValueTask<int>(context.Return({returnValueExpressions[0]}, {returnValueExpressions[1]}, {returnValueExpressions[2]}));"
                );
                break;
            default:
                builder.AppendLine(
                    $"var __returnValues = context.GetReturnBuffer({returnValueExpressions.Count});"
                );
                for (var i = 0; i < returnValueExpressions.Count; i++)
                {
                    builder.AppendLine($"__returnValues[{i}] = {returnValueExpressions[i]};");
                }

                builder.AppendLine(
                    methodMetadata.IsAsync
                        ? $"return {returnValueExpressions.Count};"
                        : $"return new global::System.Threading.Tasks.ValueTask<int>({returnValueExpressions.Count});"
                );

                break;
        }
    }

    /// <summary>
    /// Returns the C# operator symbol for the given method name, or null if it
    /// is not a supported user-defined operator.
    /// </summary>
    static string? GetOperatorSymbol(string methodName, int parameterCount)
    {
        return methodName switch
        {
            "op_Addition" => "+",
            "op_Subtraction" when parameterCount == 2 => "-",
            "op_Subtraction" when parameterCount == 1 => "-",
            "op_Multiply" => "*",
            "op_Division" => "/",
            "op_Modulus" => "%",
            "op_UnaryNegation" => "-",
            "op_Equality" => "==",
            "op_LessThan" => "<",
            "op_LessThanOrEqual" => "<=",
            _ => null,
        };
    }

    /// <summary>
    /// Emits a C# operator invocation expression (e.g. "(arg0 + arg1)").
    /// Returns true if the method was a supported operator; false otherwise.
    /// </summary>
    static bool TryEmitOperatorCall(
        MethodMetadata methodMetadata,
        CodeBuilder builder,
        List<string> callArguments)
    {
        var op = GetOperatorSymbol(methodMetadata.Symbol.Name, methodMetadata.Symbol.Parameters.Length);
        if (op == null)
            return false;

        var isUnary = methodMetadata.Symbol.Parameters.Length == 1;
        builder.Append("(", false);
        if (isUnary)
        {
            builder.Append(op, false);
            builder.Append(callArguments[0], false);
        }
        else
        {
            builder.Append(callArguments[0], false);
            builder.Append(" " + op + " ", false);
            builder.Append(callArguments[1], false);
        }
        builder.Append(")", false);
        return true;
    }

    /// <summary>Emits the shared metatable, inside __Cache and after the functions it refers to.</summary>
    static void EmitMetatable(
        CodeBuilder builder,
        IEnumerable<LuaObjectMetamethod> metamethods,
        TempCollections tempCollections
    )
    {
        builder.AppendLine("static global::Lua.LuaTable __CreateMetatable()");
        using (builder.BeginBlockScope())
        {
            builder.AppendLine("var metatable = new global::Lua.LuaTable();");
            foreach (var metamethod in metamethods)
            {
                var metaMethodName = metamethod.ToString();
                if (!tempCollections.MetamethodFunctions.TryGetValue(metamethod, out var function))
                {
                    function = $"__metamethod_{metaMethodName.ToLower()}";
                }

                builder.AppendLine(
                    $"metatable[global::Lua.Runtime.Metamethods.{metaMethodName}] = {function};"
                );
            }
            builder.AppendLine("metatable.Freeze();");
            builder.AppendLine("return metatable;");
        }

        builder.AppendLine(
            "internal static readonly global::Lua.LuaTable __metatable = __CreateMetatable();"
        );
    }

    /// <summary>
    /// Emits ILuaUserData.Metatable on the type itself: an explicit implementation for classes and
    /// structs, a default implementation for interfaces.
    /// </summary>
    static void EmitMetatableProperty(TypeMetadata typeMetadata, CodeBuilder builder)
    {
        if (typeMetadata.Symbol.IsValueType)
        {
            builder.AppendLine("global::Lua.LuaTable? global::Lua.ILuaUserData.Metatable");
            using (builder.BeginBlockScope())
            {
                builder.AppendLine("get => __Cache.__metatable;");
                builder.AppendLine(
                    @"set => throw new global::System.InvalidOperationException(""The metatable of a [LuaObject] struct cannot be replaced."");"
                );
            }
            return;
        }

        builder.AppendLine("global::Lua.LuaTable? global::Lua.ILuaUserData.Metatable");
        using (builder.BeginBlockScope())
        {
            builder.AppendLine("get");
            using (builder.BeginBlockScope())
            {
                builder.AppendLine(
                    "var overrides = global::System.Threading.Volatile.Read(ref __metatableOverrides);"
                );
                builder.AppendLine(
                    "return overrides != null && overrides.TryGetValue(this, out var entry) ? entry.Value : __Cache.__metatable;"
                );
            }
            builder.AppendLine("set");
            using (builder.BeginBlockScope())
            {
                builder.AppendLine(
                    "__GetMetatableOverrides().GetValue(this, _ => new __MetatableOverride(value)).Value = value;"
                );
            }
        }

        builder.AppendLine("private sealed class __MetatableOverride");
        using (builder.BeginBlockScope())
        {
            builder.AppendLine("public volatile global::Lua.LuaTable? Value;");
            builder.AppendLine(
                "public __MetatableOverride(global::Lua.LuaTable? value) => Value = value;"
            );
        }
        builder.AppendLine(
            "private static global::System.Runtime.CompilerServices.ConditionalWeakTable<object, __MetatableOverride>? __metatableOverrides;"
        );
        builder.AppendLine(
            "private static global::System.Runtime.CompilerServices.ConditionalWeakTable<object, __MetatableOverride> __GetMetatableOverrides()"
        );
        using (builder.BeginBlockScope())
        {
            builder.AppendLine(
                "var overrides = global::System.Threading.Volatile.Read(ref __metatableOverrides);"
            );
            builder.AppendLine("if (overrides != null) return overrides;");
            builder.AppendLine("overrides = new();");
            builder.AppendLine(
                "return global::System.Threading.Interlocked.CompareExchange(ref __metatableOverrides, overrides, null) ?? overrides;"
            );
        }
        builder.AppendLine();
    }
}
