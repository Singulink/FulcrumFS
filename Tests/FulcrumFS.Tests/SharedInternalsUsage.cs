using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace FulcrumFS;

// What an assembly uses of another one that is not public there, read from the metadata of both. Whoever is granted the internals of an assembly has them
// compiled like anything else, so nothing but its metadata says which of them it uses.
//
// Looked at are the types that it names; the members that it names, told apart by their signatures, those of generic types and of base types included; and the
// methods with which it overrides or implements one, which it does not name. A protected member counts as public, since any other assembly could use it.
//
// Two uses leave no trace: a constant, whose value is compiled in (see FindInternalConstants), and the nameof of a member, which depends on nothing.
internal sealed class SharedInternalsUsage
{
    private readonly Side _user;
    private readonly Side _shared;
    private readonly Func<string, bool> _isAllowed;
    private readonly List<string> _internals = [];
    private readonly HashSet<string> _publicTypes = [];
    private readonly HashSet<string> _allowedTypes = [];

    private SharedInternalsUsage(Side user, Side shared, Func<string, bool> isAllowed)
    {
        _user = user;
        _shared = shared;
        _isAllowed = isAllowed;
    }

    // Each type or member that is not public, with what the assembly does with it.
    public IReadOnlyList<string> Internals => _internals;

    public int PublicTypeCount => _publicTypes.Count;

    public int ContractTypeCount => _allowedTypes.Count;

    // The members that were found and compared.
    public int MemberCount { get; private set; }

    // The types are given to isAllowed with their namespace, and with the types that they are nested in before a '+'.
    public static SharedInternalsUsage Find(string userPath, string sharedPath, Func<string, bool> isAllowed)
    {
        using var user = new Side(userPath);
        using var shared = new Side(sharedPath);
        var usage = new SharedInternalsUsage(user, shared, isAllowed);

        usage.FindTypes();
        usage.FindMembers();
        usage.FindOverrides();

        return usage;
    }

    public static IReadOnlyList<string> FindInternalConstants(string sharedPath, Func<string, bool> isAllowed)
    {
        using var shared = new Side(sharedPath);
        var constants = new List<string>();

        foreach (var (name, handle) in shared.Types)
        {
            foreach (var fieldHandle in shared.Metadata.GetTypeDefinition(handle).GetFields())
            {
                var field = shared.Metadata.GetFieldDefinition(fieldHandle);

                // Those of a private type nobody else can reach.
                if (field.Attributes.HasFlag(FieldAttributes.Literal) && !isAllowed(name) && !shared.IsPrivate(handle) &&
                    (IsInternal(field.Attributes) || (!IsPrivate(field.Attributes) && !shared.IsPublic(handle))))
                {
                    constants.Add($"{name}.{shared.Metadata.GetString(field.Name)}");
                }
            }
        }

        return constants;
    }

    private static bool IsPrivate(FieldAttributes attributes) => (attributes & FieldAttributes.FieldAccessMask) is FieldAttributes.Private;

    private static bool IsInternal(FieldAttributes attributes)
    {
        return (attributes & FieldAttributes.FieldAccessMask) is FieldAttributes.Assembly or FieldAttributes.FamANDAssem;
    }

    // The access of a method has the same values as that of a field.
    private static bool IsInternal(MethodAttributes attributes)
    {
        return (attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Assembly or MethodAttributes.FamANDAssem;
    }

    private void FindTypes()
    {
        foreach (var handle in _user.Metadata.TypeReferences)
        {
            if (FindShared(handle) is not { } type)
                continue;

            if (_isAllowed(type.Name))
                _allowedTypes.Add(type.Name);
            else if (_shared.IsPublic(type.Handle))
                _publicTypes.Add(type.Name);
            else
                _internals.Add($"names the type {type.Name}");
        }
    }

    private void FindMembers()
    {
        foreach (var handle in _user.Metadata.MemberReferences)
        {
            var member = _user.Metadata.GetMemberReference(handle);

            // The type of a member of List<int> is a specification, and the member itself has the signature that it has in List<T>.
            if (FindShared(_user.GetGenericDefinition(member.Parent)) is not { } type)
                continue;

            string name = _user.Metadata.GetString(member.Name);
            string signature = _user.GetSignature(member);
            var found = FindMember(type.Handle, name, signature) ??
                throw new ShouldAssertException($"The member {type.Name}.{name} {signature} was not found. The test does not read it right.");

            MemberCount++;

            if (found.IsInternal && !_isAllowed(found.TypeName))
                _internals.Add($"uses the member {found.TypeName}.{name} {signature}");
        }
    }

    // The member of a type or of one of its base types in the shared assembly. A base type of another assembly ends the search, with what is public there.
    private (string TypeName, bool IsInternal)? FindMember(TypeDefinitionHandle handle, string name, string signature)
    {
        while (true)
        {
            var type = _shared.Metadata.GetTypeDefinition(handle);
            string typeName = _shared.GetName(handle);

            foreach (var methodHandle in type.GetMethods())
            {
                var method = _shared.Metadata.GetMethodDefinition(methodHandle);

                if (_shared.Metadata.StringComparer.Equals(method.Name, name) && _shared.GetSignature(method, []) == signature)
                    return (typeName, IsInternal(method.Attributes));
            }

            foreach (var fieldHandle in type.GetFields())
            {
                var field = _shared.Metadata.GetFieldDefinition(fieldHandle);

                if (_shared.Metadata.StringComparer.Equals(field.Name, name) && _shared.GetSignature(field) == signature)
                    return (typeName, IsInternal(field.Attributes));
            }

            // The arguments of a generic base type would have to be put into the signature, which no member needs that a compiler names by the type that has it.
            if (type.BaseType.Kind is not HandleKind.TypeDefinition)
                return type.BaseType.IsNil ? null : (typeName, false);

            handle = (TypeDefinitionHandle)type.BaseType;
        }
    }

    // A method that overrides one is only marked as doing so, and the base type is to be searched for the one that it is.
    private void FindOverrides()
    {
        foreach (var (userTypeName, handle) in _user.Types)
        {
            var type = _user.Metadata.GetTypeDefinition(handle);
            var overriding = new HashSet<string>();
            var implementing = new HashSet<string>();

            foreach (var methodHandle in type.GetMethods())
            {
                var method = _user.Metadata.GetMethodDefinition(methodHandle);

                if (!method.Attributes.HasFlag(MethodAttributes.Virtual))
                    continue;

                string text = $"{_user.Metadata.GetString(method.Name)} {_user.GetSignature(method, [])}";
                implementing.Add(text);

                if (!method.Attributes.HasFlag(MethodAttributes.NewSlot))
                    overriding.Add(text);
            }

            if (implementing.Count is 0)
                continue;

            FindOverridden(userTypeName, overriding, _user, type.BaseType, []);

            foreach (var interfaceHandle in type.GetInterfaceImplementations())
                FindOverridden(userTypeName, implementing, _user, _user.Metadata.GetInterfaceImplementation(interfaceHandle).Interface, []);
        }
    }

    // Goes from a type up through its base types and interfaces, which are in either assembly, with the arguments of the generic ones.
    private void FindOverridden(string userTypeName, HashSet<string> methods, Side side, EntityHandle handle, ImmutableArray<string> outerArguments)
    {
        if (handle.IsNil)
            return;

        var arguments = side.GetTypeArguments(handle, outerArguments);
        var definition = side.GetGenericDefinition(handle);

        if (side == _user && FindShared(definition) is { } type)
        {
            side = _shared;
            definition = type.Handle;
        }

        // Of a third assembly, which grants nothing.
        if (definition.Kind is not HandleKind.TypeDefinition)
            return;

        var typeDefinition = side.Metadata.GetTypeDefinition((TypeDefinitionHandle)definition);

        if (side == _shared)
        {
            string typeName = _shared.GetName((TypeDefinitionHandle)definition);

            foreach (var methodHandle in typeDefinition.GetMethods())
            {
                var method = _shared.Metadata.GetMethodDefinition(methodHandle);

                if (!method.Attributes.HasFlag(MethodAttributes.Virtual) || !IsInternal(method.Attributes) || _isAllowed(typeName))
                    continue;

                string text = $"{_shared.Metadata.GetString(method.Name)} {_shared.GetSignature(method, arguments)}";

                if (methods.Contains(text))
                    _internals.Add($"overrides the member {typeName}.{text} in {userTypeName}");
            }
        }

        FindOverridden(userTypeName, methods, side, typeDefinition.BaseType, arguments);

        foreach (var interfaceHandle in typeDefinition.GetInterfaceImplementations())
            FindOverridden(userTypeName, methods, side, side.Metadata.GetInterfaceImplementation(interfaceHandle).Interface, arguments);
    }

    // The type of the shared assembly that a reference of the other one names, or null for one of any other assembly.
    private (string Name, TypeDefinitionHandle Handle)? FindShared(EntityHandle handle)
    {
        if (handle.Kind is not HandleKind.TypeReference)
            return null;

        var reference = _user.Metadata.GetTypeReference((TypeReferenceHandle)handle);

        while (reference.ResolutionScope.Kind is HandleKind.TypeReference)
            reference = _user.Metadata.GetTypeReference((TypeReferenceHandle)reference.ResolutionScope);

        if (reference.ResolutionScope.Kind is not HandleKind.AssemblyReference ||
            _user.Metadata.GetString(_user.Metadata.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name) != _shared.AssemblyName)
        {
            return null;
        }

        string name = _user.GetName(handle);
        return (name, _shared.Types[name]);
    }

    // One of the two assemblies.
    private sealed class Side : IDisposable
    {
        private readonly PEReader _reader;
        private readonly SignatureText _text;

        public Side(string path)
        {
            _reader = new PEReader(File.OpenRead(path));
            Metadata = _reader.GetMetadataReader();
            _text = new SignatureText(this);
            AssemblyName = Metadata.GetString(Metadata.GetAssemblyDefinition().Name);
            Types = Metadata.TypeDefinitions.ToDictionary(h => GetName(h), h => h, StringComparer.Ordinal);
        }

        public MetadataReader Metadata { get; }

        public string AssemblyName { get; }

        public IReadOnlyDictionary<string, TypeDefinitionHandle> Types { get; }

        public void Dispose() => _reader.Dispose();

        // Without the assembly, so that both sides give a type the same name.
        public string GetName(EntityHandle handle)
        {
            if (handle.Kind is HandleKind.TypeDefinition)
            {
                var type = Metadata.GetTypeDefinition((TypeDefinitionHandle)handle);
                return GetName(type.Namespace, type.Name, type.GetDeclaringType());
            }

            var reference = Metadata.GetTypeReference((TypeReferenceHandle)handle);
            return GetName(reference.Namespace, reference.Name, reference.ResolutionScope.Kind is HandleKind.TypeReference ? reference.ResolutionScope : default);
        }

        private string GetName(StringHandle namespaceHandle, StringHandle nameHandle, EntityHandle outer)
        {
            string name = Metadata.GetString(nameHandle);

            if (!outer.IsNil)
                return $"{GetName(outer)}+{name}";

            return namespaceHandle.IsNil ? name : $"{Metadata.GetString(namespaceHandle)}.{name}";
        }

        public bool IsPublic(TypeDefinitionHandle handle)
        {
            var type = Metadata.GetTypeDefinition(handle);

            return (type.Attributes & TypeAttributes.VisibilityMask) switch
            {
                TypeAttributes.Public => true,
                TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem => IsPublic(type.GetDeclaringType()),
                _ => false,
            };
        }

        public bool IsPrivate(TypeDefinitionHandle handle)
        {
            var type = Metadata.GetTypeDefinition(handle);

            return (type.Attributes & TypeAttributes.VisibilityMask) is TypeAttributes.NestedPrivate ||
                (!type.GetDeclaringType().IsNil && IsPrivate(type.GetDeclaringType()));
        }

        // Of a generic type with its arguments, the type itself.
        public EntityHandle GetGenericDefinition(EntityHandle handle)
        {
            if (handle.Kind is not HandleKind.TypeSpecification)
                return handle;

            // The first byte says what it is: a generic type with its arguments, followed by whether it is a class and by the type.
            var blob = Metadata.GetBlobReader(Metadata.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);

            if (blob.ReadSignatureTypeCode() is not SignatureTypeCode.GenericTypeInstance)
                return default;

            blob.ReadCompressedInteger();
            return blob.ReadTypeHandle();
        }

        public ImmutableArray<string> GetTypeArguments(EntityHandle handle, ImmutableArray<string> outerArguments)
        {
            if (handle.Kind is not HandleKind.TypeSpecification)
                return [];

            var arguments = new ArgumentsText(this);
            Metadata.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(arguments, outerArguments);

            return arguments.Outermost;
        }

        // With arguments, those stand for the type parameters of the type that has the method.
        public string GetSignature(MethodDefinition method, ImmutableArray<string> arguments)
        {
            return SignatureText.Format(method.DecodeSignature(_text, arguments));
        }

        public string GetSignature(FieldDefinition field) => field.DecodeSignature(_text, []);

        public string GetSignature(MemberReference member)
        {
            return member.GetKind() is MemberReferenceKind.Method
                ? SignatureText.Format(member.DecodeMethodSignature(_text, []))
                : member.DecodeFieldSignature(_text, []);
        }
    }

    // Writes signatures as text that is the same for the same signature on both sides. The context is the arguments of the type, or nothing.
    private class SignatureText(Side side) : ISignatureTypeProvider<string, ImmutableArray<string>>
    {
        public static string Format(MethodSignature<string> signature)
        {
            string kind = signature.Header.IsInstance ? string.Empty : "static ";
            string generic = signature.GenericParameterCount > 0 ? $"`{signature.GenericParameterCount}" : string.Empty;

            return $"{kind}{generic}({string.Join(", ", signature.ParameterTypes)}) : {signature.ReturnType}";
        }

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => side.GetName(handle);

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => side.GetName(handle);

        public string GetTypeFromSpecification(
            MetadataReader reader, ImmutableArray<string> genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        {
            return reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        }

        public virtual string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments)
        {
            return $"{genericType}<{string.Join(", ", typeArguments)}>";
        }

        public string GetGenericTypeParameter(ImmutableArray<string> genericContext, int index)
        {
            return genericContext.IsDefaultOrEmpty ? $"!{index}" : genericContext[index];
        }

        public string GetGenericMethodParameter(ImmutableArray<string> genericContext, int index) => $"!!{index}";

        public string GetSZArrayType(string elementType) => $"{elementType}[]";

        public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{new string(',', shape.Rank - 1)}]";

        public string GetByReferenceType(string elementType) => $"{elementType}&";

        public string GetPointerType(string elementType) => $"{elementType}*";

        public string GetPinnedType(string elementType) => elementType;

        public string GetFunctionPointerType(MethodSignature<string> signature) => $"delegate*{Format(signature)}";

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired)
        {
            return $"{unmodifiedType} {(isRequired ? "modreq" : "modopt")}({modifier})";
        }
    }

    // Keeps the arguments of the outermost generic type of a specification, which is decoded last.
    private sealed class ArgumentsText(Side side) : SignatureText(side)
    {
        public ImmutableArray<string> Outermost { get; private set; } = [];

        public override string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments)
        {
            Outermost = typeArguments;
            return base.GetGenericInstantiation(genericType, typeArguments);
        }
    }
}
