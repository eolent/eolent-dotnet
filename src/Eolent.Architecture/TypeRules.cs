using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Eolent.Architecture;

/// <summary>Checks the compiled types of a layer assembly against the layer's banned namespaces.</summary>
/// <remarks>
/// Reads the assembly's metadata with <c>System.Reflection.Metadata</c> (part of the runtime, no package) and collects, per type, the namespace of every type it
/// names: base type, interfaces, generic constraints, attributes, field/property/event types, method signatures, local variables, catch types and every type,
/// method or field a method body refers to; attribute arguments are decoded too (typeof(X), enum values). Types the compiler generates inside another type (closures, state machines, names starting with <c>&lt;</c>) count for
/// the type that contains them. A namespace is banned when it equals a banned namespace or lies below it.
/// </remarks>
public static partial class TypeRules
{
    private static readonly Dictionary<ushort, OpCode> OpCodeTable = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => (ushort)o.Value);

    /// <summary>The full names of the types that depend on a banned namespace.</summary>
    public static IReadOnlyList<string> Violations(Assembly assembly, IReadOnlyList<string> bannedNamespaces, string? inNamespace = null)
    {
        if (string.IsNullOrEmpty(assembly.Location))
        {
            throw new ArgumentException("The assembly has no file on disk; the rule reads its metadata from the file.", nameof(assembly));
        }

        using var stream = System.IO.File.OpenRead(assembly.Location);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var collector = new Collector(reader, pe);

        var namespacesByType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var handle in reader.TypeDefinitions)
        {
            var owner = Owner(reader, handle);
            var ownerName = FullName(reader, owner);
            // <Module> and top-level types the compiler or a source generator makes (names start with '<', for example the [GeneratedRegex] classes) are not types of the code.
            if (ownerName.Length == 0 || IsGenerated(reader, owner))
            {
                continue;
            }

            if (inNamespace is not null && !NamespaceOf(reader, owner).StartsWith(inNamespace, StringComparison.Ordinal))
            {
                continue;
            }

            if (!namespacesByType.TryGetValue(ownerName, out var set))
            {
                namespacesByType[ownerName] = set = new HashSet<string>(StringComparer.Ordinal);
            }

            collector.CollectType(handle, set);
        }

        return namespacesByType
            .Where(t => t.Value.Any(ns => bannedNamespaces.Any(b => ns == b || ns.StartsWith(b + ".", StringComparison.Ordinal))))
            .Select(t => t.Key)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    // A compiler-generated nested type (closure, state machine) belongs to the type that contains it.
    private static TypeDefinitionHandle Owner(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var def = reader.GetTypeDefinition(handle);
        while (!def.GetDeclaringType().IsNil && reader.GetString(def.Name).StartsWith('<'))
        {
            handle = def.GetDeclaringType();
            def = reader.GetTypeDefinition(handle);
        }

        return handle;
    }

    // The outermost type of the chain starts with '<': <Module>, a source generator's classes (the [GeneratedRegex] output) and the compiler's synthesized types.
    private static bool IsGenerated(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var def = reader.GetTypeDefinition(handle);
        while (!def.GetDeclaringType().IsNil)
        {
            def = reader.GetTypeDefinition(def.GetDeclaringType());
        }

        return reader.GetString(def.Name).StartsWith('<');
    }

    private static string NamespaceOf(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var def = reader.GetTypeDefinition(handle);
        return def.GetDeclaringType().IsNil ? reader.GetString(def.Namespace) : NamespaceOf(reader, def.GetDeclaringType());
    }

    private static string FullName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var def = reader.GetTypeDefinition(handle);
        var name = reader.GetString(def.Name);
        return def.GetDeclaringType().IsNil
            ? (def.Namespace.IsNil ? name : reader.GetString(def.Namespace) + "." + name)
            : FullName(reader, def.GetDeclaringType()) + "/" + name;
    }

    private sealed partial class Collector(MetadataReader reader, PEReader pe) : ISignatureTypeProvider<string, object?>, ICustomAttributeTypeProvider<string>
    {
        private HashSet<string> _sink = [];

        public void CollectType(TypeDefinitionHandle handle, HashSet<string> into)
        {
            _sink = into;
            var type = reader.GetTypeDefinition(handle);
            Entity(type.BaseType);
            foreach (var i in type.GetInterfaceImplementations())
            {
                Entity(reader.GetInterfaceImplementation(i).Interface);
            }

            Parameters(type.GetGenericParameters());
            Attributes(type.GetCustomAttributes());

            foreach (var f in type.GetFields())
            {
                var field = reader.GetFieldDefinition(f);
                field.DecodeSignature(this, null);
                Attributes(field.GetCustomAttributes());
            }

            foreach (var p in type.GetProperties())
            {
                var property = reader.GetPropertyDefinition(p);
                property.DecodeSignature(this, null);
                Attributes(property.GetCustomAttributes());
            }

            foreach (var e in type.GetEvents())
            {
                var ev = reader.GetEventDefinition(e);
                Entity(ev.Type);
                Attributes(ev.GetCustomAttributes());
            }

            foreach (var m in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(m);
                method.DecodeSignature(this, null);
                Parameters(method.GetGenericParameters());
                Attributes(method.GetCustomAttributes());
                foreach (var p in method.GetParameters())
                {
                    Attributes(reader.GetParameter(p).GetCustomAttributes());
                }

                if (method.RelativeVirtualAddress != 0)
                {
                    Body(pe.GetMethodBody(method.RelativeVirtualAddress));
                }
            }
        }

        private void Parameters(GenericParameterHandleCollection parameters)
        {
            foreach (var h in parameters)
            {
                foreach (var c in reader.GetGenericParameter(h).GetConstraints())
                {
                    Entity(reader.GetGenericParameterConstraint(c).Type);
                }
            }
        }

        private void Attributes(CustomAttributeHandleCollection attributes)
        {
            foreach (var a in attributes)
            {
                var attribute = reader.GetCustomAttribute(a);
                Entity(attribute.Constructor);
                try
                {
                    // The arguments are a blob: typeof(X) and enum values name types that no metadata token points to. Decoding records them through the provider.
                    attribute.DecodeValue(this);
                }
                catch (Exception e) when (e is BadImageFormatException or ArgumentException or InvalidOperationException or NotSupportedException)
                {
                    // An argument that cannot be decoded (an enum from an assembly that is not loaded, with an underlying type other than int, read at the wrong width) is skipped; the constructor above still counts.
                }
            }
        }

        private void Body(MethodBodyBlock body)
        {
            if (!body.LocalSignature.IsNil)
            {
                reader.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(this, null);
            }

            foreach (var region in body.ExceptionRegions)
            {
                Entity(region.CatchType);
            }

            var il = body.GetILBytes() ?? [];
            var pos = 0;
            while (pos < il.Length)
            {
                ushort code = il[pos++];
                if (code == 0xFE)
                {
                    code = (ushort)(0xFE00 | il[pos++]);
                }

                var op = OpCodeTable[code];
                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                        pos += 1;
                        break;
                    case OperandType.InlineVar:
                        pos += 2;
                        break;
                    case OperandType.InlineI8 or OperandType.InlineR:
                        pos += 8;
                        break;
                    case OperandType.InlineSwitch:
                        pos += 4 + (4 * BitConverter.ToInt32(il, pos));
                        break;
                    case OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineType or OperandType.InlineTok or OperandType.InlineSig:
                        Entity(MetadataTokens.EntityHandle(BitConverter.ToInt32(il, pos)));
                        pos += 4;
                        break;
                    default: // InlineBrTarget, InlineI, InlineString, ShortInlineR
                        pos += 4;
                        break;
                }
            }
        }

        // Records the namespace of every type the entity names.
        private void Entity(EntityHandle handle)
        {
            if (handle.IsNil)
            {
                return;
            }

            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    _sink.Add(NamespaceOf(reader, (TypeDefinitionHandle)handle));
                    break;
                case HandleKind.TypeReference:
                    _sink.Add(RefNamespace((TypeReferenceHandle)handle));
                    break;
                case HandleKind.TypeSpecification:
                    reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, null);
                    break;
                case HandleKind.FieldDefinition:
                    // Only where the member lives: the signature of a member that is called is not a dependency of the caller.
                    Entity(reader.GetFieldDefinition((FieldDefinitionHandle)handle).GetDeclaringType());
                    break;
                case HandleKind.MethodDefinition:
                    Entity(reader.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType());
                    break;
                case HandleKind.MemberReference:
                    Entity(reader.GetMemberReference((MemberReferenceHandle)handle).Parent);
                    break;
                case HandleKind.MethodSpecification:
                    var spec = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                    Entity(spec.Method);
                    spec.DecodeSignature(this, null);
                    break;
                case HandleKind.StandaloneSignature:
                    reader.GetStandaloneSignature((StandaloneSignatureHandle)handle).DecodeMethodSignature(this, null);
                    break;
            }
        }

        private string RefNamespace(TypeReferenceHandle handle)
        {
            var r = reader.GetTypeReference(handle);
            return r.ResolutionScope.Kind == HandleKind.TypeReference
                ? RefNamespace((TypeReferenceHandle)r.ResolutionScope)
                : reader.GetString(r.Namespace);
        }

        public string GetPrimitiveType(PrimitiveTypeCode typeCode)
        {
            _sink.Add("System"); // bool, int, string, object ... are System types
            return typeCode.ToString();
        }

        public string GetTypeFromDefinition(MetadataReader metadata, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            Entity(handle);
            return FullName(metadata, handle);
        }

        public string GetTypeFromReference(MetadataReader metadata, TypeReferenceHandle handle, byte rawTypeKind)
        {
            Entity(handle);
            var reference = metadata.GetTypeReference(handle);
            return RefNamespace(handle) + "." + metadata.GetString(reference.Name);
        }

        public string GetTypeFromSpecification(MetadataReader metadata, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            => metadata.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[,]";

        public string GetByReferenceType(string elementType) => elementType + "&";

        public string GetPointerType(string elementType) => elementType + "*";

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => genericType;

        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";

        public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;

        public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;

        public string GetPinnedType(string elementType) => elementType;

        public string GetSystemType()
        {
            _sink.Add("System");
            return "System.Type";
        }

        public bool IsSystemType(string type) => type == "System.Type";

        // The serialized name of a type in an attribute argument: "Ns.Outer+Inner, Assembly, Version=..." (generic arguments follow in [[...]]).
        public string GetTypeFromSerializedName(string name)
        {
            foreach (System.Text.RegularExpressions.Match m in SerializedTypeName().Matches(name))
            {
                var typeName = m.Groups[1].Value;
                var plus = typeName.IndexOf('+', StringComparison.Ordinal);
                var outer = plus < 0 ? typeName : typeName[..plus];
                var dot = outer.LastIndexOf('.');
                _sink.Add(dot < 0 ? string.Empty : outer[..dot]);
            }

            return name;
        }

        // The width of an enum argument in the attribute blob depends on the enum's underlying type. An enum of this assembly is read from its value__ field; any other
        // is looked up among the assemblies loaded in this process (the BCL enums an attribute usually names). Only an enum found nowhere falls back to int.
        public PrimitiveTypeCode GetUnderlyingEnumType(string type)
        {
            foreach (var handle in reader.TypeDefinitions)
            {
                if (FullName(reader, handle) != type)
                {
                    continue;
                }

                foreach (var fieldHandle in reader.GetTypeDefinition(handle).GetFields())
                {
                    var field = reader.GetFieldDefinition(fieldHandle);
                    if (reader.GetString(field.Name) == "value__")
                    {
                        var blob = reader.GetBlobReader(field.Signature);
                        blob.ReadByte(); // FIELD calling convention
                        return (PrimitiveTypeCode)blob.ReadByte();
                    }
                }
            }

            var comma = type.IndexOf(',', StringComparison.Ordinal);
            var name = comma < 0 ? type : type[..comma];
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var found = assembly.GetType(name, throwOnError: false);
                if (found is { IsEnum: true })
                {
                    return Type.GetTypeCode(Enum.GetUnderlyingType(found)) switch
                    {
                        TypeCode.SByte => PrimitiveTypeCode.SByte,
                        TypeCode.Byte => PrimitiveTypeCode.Byte,
                        TypeCode.Int16 => PrimitiveTypeCode.Int16,
                        TypeCode.UInt16 => PrimitiveTypeCode.UInt16,
                        TypeCode.UInt32 => PrimitiveTypeCode.UInt32,
                        TypeCode.Int64 => PrimitiveTypeCode.Int64,
                        TypeCode.UInt64 => PrimitiveTypeCode.UInt64,
                        _ => PrimitiveTypeCode.Int32,
                    };
                }
            }

            return PrimitiveTypeCode.Int32;
        }

        [System.Text.RegularExpressions.GeneratedRegex(@"(?:^|\[\[|\],\[)([\w.+`]+)(?=\[|\s*,|$)")]
        private static partial System.Text.RegularExpressions.Regex SerializedTypeName();
    }
}
