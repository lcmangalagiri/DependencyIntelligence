using System.Text;

namespace DependencyIntelligence.RiskEngine.ApiSurface;

/// <summary>
/// Lists the public API of compiled Java classes by reading <c>.class</c> files directly (JVMS chapter 4).
/// Nothing is loaded or executed. Signatures use the erased descriptors the JVM itself uses, so generic type
/// arguments are not part of the comparison.
///
/// Covered: public classes (including nested public and protected ones, whose class flags are public), their kind,
/// superclass and interfaces, and their public and protected methods, constructors and fields.
/// Not covered: annotations, generic signatures, constant values, exceptions, and member modifiers other than
/// <c>static</c>. Synthetic and bridge members and anonymous classes are ignored.
/// </summary>
public static class JavaClassApiExtractor
{
    private const ushort AccPublic = 0x0001, AccProtected = 0x0004, AccStatic = 0x0008, AccBridge = 0x0040;
    private const ushort AccInterface = 0x0200, AccAnnotation = 0x2000, AccSynthetic = 0x1000, AccEnum = 0x4000, AccModule = 0x8000;

    /// <exception cref="InvalidDataException">The bytes are not a valid class file.</exception>
    public static void Extract(byte[] classFile, HashSet<string> surface)
    {
        var reader = new ClassReader(classFile);

        if (reader.U4() != 0xCAFEBABE) throw new InvalidDataException("Not a Java class file.");
        reader.U2(); // minor
        reader.U2(); // major

        var constants = ReadConstantPool(reader);

        var access = reader.U2();
        var thisName = ClassName(constants, reader.U2());
        var superIndex = reader.U2();
        var superName = superIndex == 0 ? null : ClassName(constants, superIndex);

        var interfaces = new List<string>();
        for (var i = reader.U2(); i > 0; i--)
            interfaces.Add(ClassName(constants, reader.U2()));

        var fields = ReadMembers(reader, constants);
        var methods = ReadMembers(reader, constants);

        if ((access & AccPublic) == 0 || (access & AccModule) != 0) return;
        if (IsSkippable(thisName)) return;

        // By long-standing Java convention a package named "internal" is not part of the supported API
        if (thisName.Contains("/internal/", StringComparison.OrdinalIgnoreCase)) return;

        var name = thisName.Replace('/', '.');
        var kind = (access & AccAnnotation) != 0 ? "annotation"
            : (access & AccInterface) != 0 ? "interface"
            : (access & AccEnum) != 0 ? "enum"
            : "class";
        surface.Add($"T:{name}:{kind}");

        if (superName is not null and not "java/lang/Object" and not "java/lang/Enum" and not "java/lang/Record")
            surface.Add($"B:{name}:{superName.Replace('/', '.')}");

        foreach (var iface in interfaces)
        {
            if (kind == "annotation" && iface == "java/lang/annotation/Annotation") continue;
            surface.Add($"I:{name}:{iface.Replace('/', '.')}");
        }

        foreach (var field in fields.Where(IsExposed))
        {
            var isStatic = (field.Access & AccStatic) != 0 ? "static " : "";
            surface.Add($"F:{isStatic}{name}.{field.Name}:{DescriptorType(field.Descriptor)}");
        }

        foreach (var method in methods.Where(IsExposed))
        {
            if (method.Name == "<clinit>") continue;
            if ((method.Access & AccBridge) != 0) continue;

            var isStatic = (method.Access & AccStatic) != 0 ? "static " : "";
            var (parameters, returns) = MethodDescriptor(method.Descriptor);
            surface.Add($"M:{isStatic}{name}.{method.Name}({string.Join(",", parameters)}):{returns}");
        }
    }

    private static bool IsExposed(Member member)
        => (member.Access & (AccPublic | AccProtected)) != 0 && (member.Access & AccSynthetic) == 0;

    /// <summary>
    /// module-info, package-info, and anonymous or local classes ("Outer$1") are not API.
    /// </summary>
    private static bool IsSkippable(string internalName)
    {
        var simple = internalName[(internalName.LastIndexOf('/') + 1)..];
        if (simple is "module-info" or "package-info") return true;

        var dollar = simple.LastIndexOf('$');
        return dollar >= 0 && dollar + 1 < simple.Length && char.IsDigit(simple[dollar + 1]);
    }

    private sealed record Member(ushort Access, string Name, string Descriptor);

    private static List<Member> ReadMembers(ClassReader reader, string?[] constants)
    {
        var members = new List<Member>();
        for (var count = reader.U2(); count > 0; count--)
        {
            var access = reader.U2();
            var name = constants[reader.U2()] ?? "?";
            var descriptor = constants[reader.U2()] ?? "";

            for (var attributes = reader.U2(); attributes > 0; attributes--)
            {
                reader.U2(); // attribute name
                reader.Skip((int)reader.U4());
            }

            members.Add(new Member(access, name, descriptor));
        }

        return members;
    }

    /// <summary>
    /// Index to string for Utf8 entries; Class entries are stored as "\0" + the index of their name.
    /// </summary>
    private static string?[] ReadConstantPool(ClassReader reader)
    {
        var count = reader.U2();
        var entries = new string?[count];

        for (var i = 1; i < count; i++)
        {
            var tag = reader.U1();
            switch (tag)
            {
                case 1: // Utf8
                    var length = reader.U2();
                    entries[i] = Encoding.UTF8.GetString(reader.Bytes(length));
                    break;
                case 7: // Class: remember where its name is
                    entries[i] = "\0" + reader.U2();
                    break;
                case 8: case 16: case 19: case 20: // String, MethodType, Module, Package
                    reader.Skip(2);
                    break;
                case 15: // MethodHandle
                    reader.Skip(3);
                    break;
                case 3: case 4: case 9: case 10: case 11: case 12: case 17: case 18:
                    reader.Skip(4);
                    break;
                case 5: case 6: // Long, Double occupy two slots
                    reader.Skip(8);
                    i++;
                    break;
                default:
                    throw new InvalidDataException($"Unknown constant pool tag {tag}.");
            }
        }

        return entries;
    }

    private static string ClassName(string?[] constants, int classIndex)
    {
        if (classIndex <= 0 || classIndex >= constants.Length || constants[classIndex] is not { } entry || entry.Length == 0 || entry[0] != '\0')
            throw new InvalidDataException("Bad class reference.");

        var nameIndex = int.Parse(entry[1..]);
        return constants[nameIndex] ?? throw new InvalidDataException("Bad class name.");
    }

    // ── descriptors ─────────────────────────────────────────

    private static (List<string> Parameters, string Returns) MethodDescriptor(string descriptor)
    {
        var parameters = new List<string>();
        var position = 1; // after '('

        while (position < descriptor.Length && descriptor[position] != ')')
            parameters.Add(ReadType(descriptor, ref position));

        position++; // ')'
        return (parameters, position < descriptor.Length ? ReadType(descriptor, ref position) : "void");
    }

    private static string DescriptorType(string descriptor)
    {
        var position = 0;
        return descriptor.Length == 0 ? "?" : ReadType(descriptor, ref position);
    }

    private static string ReadType(string descriptor, ref int position)
    {
        var dimensions = 0;
        while (position < descriptor.Length && descriptor[position] == '[')
        {
            dimensions++;
            position++;
        }

        if (position >= descriptor.Length) return "?";

        string type;
        switch (descriptor[position])
        {
            case 'B': type = "byte"; position++; break;
            case 'C': type = "char"; position++; break;
            case 'D': type = "double"; position++; break;
            case 'F': type = "float"; position++; break;
            case 'I': type = "int"; position++; break;
            case 'J': type = "long"; position++; break;
            case 'S': type = "short"; position++; break;
            case 'Z': type = "boolean"; position++; break;
            case 'V': type = "void"; position++; break;
            case 'L':
                var end = descriptor.IndexOf(';', position);
                if (end < 0) return "?";
                type = descriptor[(position + 1)..end].Replace('/', '.');
                position = end + 1;
                break;
            default:
                return "?";
        }

        return type + string.Concat(Enumerable.Repeat("[]", dimensions));
    }

    /// <summary>
    /// Big-endian reader over the class file bytes.
    /// </summary>
    private sealed class ClassReader(byte[] data)
    {
        private int _position;

        public byte U1() => Take(1)[0];
        public ushort U2() { var b = Take(2); return (ushort)((b[0] << 8) | b[1]); }
        public uint U4() { var b = Take(4); return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3]; }
        public byte[] Bytes(int count) => Take(count);
        public void Skip(int count) => Take(count);

        private byte[] Take(int count)
        {
            if (count < 0 || _position + count > data.Length) throw new InvalidDataException("Unexpected end of class file.");
            var slice = data[_position..(_position + count)];
            _position += count;
            return slice;
        }
    }
}
