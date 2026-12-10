using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace DependencyIntelligence.RiskEngine.ApiSurface;

/// <summary>
/// Lists the public API of a managed assembly as stable signature strings by reading its metadata.
/// The assembly is only parsed, never loaded or executed, so untrusted packages are safe to inspect.
///
/// Covered: public and protected types (including nested), their kind, base type and interfaces, and their public and
/// protected methods, constructors, properties, fields and events, with parameter and return types.
/// Not covered: attributes, default values, constraints on generic parameters, member modifiers other than
/// <c>static</c>, and behavior. Adding an interface member or making a class sealed is therefore not reported.
/// </summary>
public static class PublicApiExtractor
{
    /// <exception cref="BadImageFormatException">The stream is not a managed assembly (for example a native DLL).</exception>
    public static HashSet<string> Extract(Stream assembly)
    {
        using var pe = new PEReader(assembly, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata)
            throw new BadImageFormatException("The file has no .NET metadata.");

        var reader = pe.GetMetadataReader();
        var types = new TypeNames(reader);
        var surface = new HashSet<string>(StringComparer.Ordinal);

        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            if (!IsExposed(reader, type)) continue;

            var name = types.Definition(typeHandle);
            if (name.Contains('<')) continue; // compiler-generated (closures, state machines)

            surface.Add($"T:{name}:{Kind(type, types)}");

            if (!type.BaseType.IsNil)
            {
                var baseName = types.Entity(type.BaseType);
                if (baseName != "System.Object" && baseName != "System.ValueType" && baseName != "System.Enum" && baseName != "System.MulticastDelegate")
                    surface.Add($"B:{name}:{baseName}");
            }

            foreach (var implementation in type.GetInterfaceImplementations())
                surface.Add($"I:{name}:{types.Entity(reader.GetInterfaceImplementation(implementation).Interface)}");

            foreach (var methodHandle in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                if (!IsExposed(method.Attributes)) continue;

                var signature = method.DecodeSignature(types, null);
                var isStatic = (method.Attributes & MethodAttributes.Static) != 0 ? "static " : "";
                var generic = signature.GenericParameterCount > 0 ? $"``{signature.GenericParameterCount}" : "";
                surface.Add($"M:{isStatic}{name}.{reader.GetString(method.Name)}{generic}({string.Join(",", signature.ParameterTypes)}):{signature.ReturnType}");
            }

            foreach (var fieldHandle in type.GetFields())
            {
                var field = reader.GetFieldDefinition(fieldHandle);
                if (!IsExposed(field.Attributes)) continue;

                var isStatic = (field.Attributes & FieldAttributes.Static) != 0 ? "static " : "";
                surface.Add($"F:{isStatic}{name}.{reader.GetString(field.Name)}:{field.DecodeSignature(types, null)}");
            }

            foreach (var propertyHandle in type.GetProperties())
            {
                var property = reader.GetPropertyDefinition(propertyHandle);
                var accessors = property.GetAccessors();
                if (!IsAccessorExposed(reader, accessors.Getter) && !IsAccessorExposed(reader, accessors.Setter)) continue;

                var signature = property.DecodeSignature(types, null);
                surface.Add($"P:{name}.{reader.GetString(property.Name)}({string.Join(",", signature.ParameterTypes)}):{signature.ReturnType}");
            }

            foreach (var eventHandle in type.GetEvents())
            {
                var evt = reader.GetEventDefinition(eventHandle);
                var accessors = evt.GetAccessors();
                if (!IsAccessorExposed(reader, accessors.Adder) && !IsAccessorExposed(reader, accessors.Remover)) continue;

                surface.Add($"E:{name}.{reader.GetString(evt.Name)}:{types.Entity(evt.Type)}");
            }
        }

        return surface;
    }

    private static bool IsExposed(MetadataReader reader, TypeDefinition type)
    {
        switch (type.Attributes & TypeAttributes.VisibilityMask)
        {
            case TypeAttributes.Public:
                return true;
            case TypeAttributes.NestedPublic:
            case TypeAttributes.NestedFamily:
            case TypeAttributes.NestedFamORAssem:
                // A nested type is only reachable if everything around it is
                var declaring = type.GetDeclaringType();
                return !declaring.IsNil && IsExposed(reader, reader.GetTypeDefinition(declaring));
            default:
                return false;
        }
    }

    private static bool IsExposed(MethodAttributes attributes)
        => (attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;

    private static bool IsExposed(FieldAttributes attributes)
        => (attributes & FieldAttributes.FieldAccessMask) is FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem;

    private static bool IsAccessorExposed(MetadataReader reader, MethodDefinitionHandle handle)
        => !handle.IsNil && IsExposed(reader.GetMethodDefinition(handle).Attributes);

    private static string Kind(TypeDefinition type, TypeNames types)
    {
        if ((type.Attributes & TypeAttributes.Interface) != 0) return "interface";
        if (type.BaseType.IsNil) return "class";

        return types.Entity(type.BaseType) switch
        {
            "System.Enum" => "enum",
            "System.ValueType" => "struct",
            "System.MulticastDelegate" => "delegate",
            _ => "class"
        };
    }

    /// <summary>
    /// Renders type references as names. Cross-assembly references are by name only, so a dependency's
    /// version does not leak into the signatures.
    /// </summary>
    private sealed class TypeNames(MetadataReader reader) : ISignatureTypeProvider<string, object?>
    {
        public string Definition(TypeDefinitionHandle handle)
        {
            var type = reader.GetTypeDefinition(handle);
            var name = reader.GetString(type.Name);
            var declaring = type.GetDeclaringType();
            if (!declaring.IsNil)
                return $"{Definition(declaring)}+{name}";

            var ns = reader.GetString(type.Namespace);
            return ns.Length == 0 ? name : $"{ns}.{name}";
        }

        public string Reference(TypeReferenceHandle handle)
        {
            var type = reader.GetTypeReference(handle);
            var name = reader.GetString(type.Name);
            if (type.ResolutionScope.Kind == HandleKind.TypeReference)
                return $"{Reference((TypeReferenceHandle)type.ResolutionScope)}+{name}";

            var ns = reader.GetString(type.Namespace);
            return ns.Length == 0 ? name : $"{ns}.{name}";
        }

        public string Entity(EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeDefinition => Definition((TypeDefinitionHandle)handle),
            HandleKind.TypeReference => Reference((TypeReferenceHandle)handle),
            HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, null),
            _ => "?"
        };

        public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{new string(',', Math.Max(0, shape.Rank - 1))}]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(",", typeArguments)}>";
        public string GetGenericMethodParameter(object? genericContext, int index) => "``" + index;
        public string GetGenericTypeParameter(object? genericContext, int index) => "`" + index;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetTypeFromDefinition(MetadataReader metadata, TypeDefinitionHandle handle, byte rawTypeKind) => Definition(handle);
        public string GetTypeFromReference(MetadataReader metadata, TypeReferenceHandle handle, byte rawTypeKind) => Reference(handle);

        public string GetTypeFromSpecification(MetadataReader metadata, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            => metadata.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    }
}

/// <summary>
/// Compares two API surfaces.
/// </summary>
public static class ApiSurfaceComparison
{
    public static (IReadOnlyList<string> Removed, int AddedCount) Diff(IReadOnlySet<string> before, IReadOnlySet<string> after)
    {
        var types = before.Concat(after)
            .Where(s => s.StartsWith("T:", StringComparison.Ordinal))
            .Select(s => s[2..s.LastIndexOf(':')])
            .ToHashSet(StringComparer.Ordinal);

        var supersOf = after
            .Where(s => s.StartsWith("S:", StringComparison.Ordinal))
            .Select(s => s[2..])
            .Select(s => (Type: s[..s.IndexOf(':')], Super: s[(s.IndexOf(':') + 1)..]))
            .GroupBy(p => p.Type)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Super).ToList(), StringComparer.Ordinal);

        // Whole types going missing matter most, then members, then supertypes
        var removed = before.Except(after)
            .Where(entry => !ReappearsOnSupertype(entry, types, supersOf, after))
            .OrderBy(s => s[0] switch { 'T' => 0, 'M' => 1, 'P' => 1, 'F' => 1, 'E' => 1, 'I' => 2, _ => 3 })
            .ThenBy(s => s, StringComparer.Ordinal)
            .ToList();
        var added = after.Except(before).Count();
        return (removed, added);
    }

    /// <summary>
    /// A member that disappeared from a type but is still available through a supertype was moved, not removed:
    /// callers keep compiling and linking. Only members of types whose supertypes are known can be checked.
    /// </summary>
    private static bool ReappearsOnSupertype(
        string entry, HashSet<string> types, Dictionary<string, List<string>> supersOf, IReadOnlySet<string> after)
    {
        if (entry.Length < 3 || entry[0] is not ('M' or 'F' or 'P' or 'E')) return false;

        var body = entry[2..];
        var staticPrefix = body.StartsWith("static ", StringComparison.Ordinal) ? "static " : "";
        body = body[staticPrefix.Length..];

        // The longest known type name that prefixes the entry is the declaring type; the rest is the member
        var declaring = types.Where(t => body.StartsWith(t + ".", StringComparison.Ordinal)).OrderByDescending(t => t.Length).FirstOrDefault();
        if (declaring is null || !supersOf.TryGetValue(declaring, out var supers)) return false;

        var member = body[(declaring.Length + 1)..];
        return supers.Any(super => after.Contains($"{entry[0]}:{staticPrefix}{super}.{member}"));
    }
}
