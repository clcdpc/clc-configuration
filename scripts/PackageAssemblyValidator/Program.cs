using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

// Inspect PE headers and ECMA-335 metadata without loading the package assembly.
try
{
    using var bytes = new MemoryStream();
    Console.OpenStandardInput().CopyTo(bytes);
    bytes.Position = 0;
    using var pe = new PEReader(bytes);
    foreach (var section in pe.PEHeaders.SectionHeaders)
    {
        var offset = section.PointerToRawData;
        var size = section.SizeOfRawData;
        if (offset < 0 || size < 0 || (size > 0 && (long)offset + size > bytes.Length))
            throw new InvalidDataException($"Truncated or invalid PE section '{section.Name}'.");
    }

    var metadata = pe.GetMetadataReader();
    var assembly = metadata.GetAssemblyDefinition();
    if (metadata.GetString(assembly.Name) != "Clc.Configuration")
        throw new InvalidDataException($"Unexpected assembly identity '{metadata.GetString(assembly.Name)}'.");

    string? version = null;
    foreach (var handle in assembly.GetCustomAttributes())
    {
        var attribute = metadata.GetCustomAttribute(handle);
        if (attribute.Constructor.Kind != HandleKind.MemberReference)
            continue;
        var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        if (constructor.Parent.Kind != HandleKind.TypeReference)
            continue;
        var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
        if (metadata.StringComparer.Equals(type.Namespace, "System.Runtime.CompilerServices") &&
            metadata.StringComparer.Equals(type.Name, "ReferenceAssemblyAttribute"))
            throw new InvalidDataException("Package contains a compiler reference assembly. The lib entry must contain the runtime assembly.");

        if (!metadata.StringComparer.Equals(type.Namespace, "System.Reflection") ||
            !metadata.StringComparer.Equals(type.Name, "AssemblyInformationalVersionAttribute"))
            continue;

        // Instance .ctor(string), followed by a single serialized string and no named arguments.
        if (version != null || type.ResolutionScope.Kind != HandleKind.AssemblyReference ||
            !metadata.StringComparer.Equals(metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name, "System.Runtime") ||
            !metadata.StringComparer.Equals(constructor.Name, ".ctor") ||
            !metadata.GetBlobBytes(constructor.Signature).AsSpan().SequenceEqual((ReadOnlySpan<byte>)[0x20, 1, 1, 0x0e]))
            throw new InvalidDataException("Invalid or duplicate AssemblyInformationalVersionAttribute.");

        var value = metadata.GetBlobReader(attribute.Value);
        if (value.ReadUInt16() != 1 || string.IsNullOrWhiteSpace(version = value.ReadSerializedString()) ||
            value.ReadUInt16() != 0 || value.RemainingBytes != 0)
            throw new InvalidDataException("Malformed AssemblyInformationalVersionAttribute.");
    }

    if (version == null)
        throw new InvalidDataException("Missing AssemblyInformationalVersionAttribute.");
    var expected = args[0];
    var revision = args[1];
    var separator = expected.Contains('+') ? "." : "+";
    var hasCommit = revision.Length is 40 or 64 && revision.All(char.IsAsciiHexDigit);
    if (version != expected && !(hasCommit && version == expected + separator + revision))
        throw new InvalidDataException($"Expected assembly informational version '{expected}', found '{version}'.");
    return 0;
}
catch (Exception error) when (error is BadImageFormatException or InvalidDataException or InvalidOperationException or IOException)
{
    Console.Error.WriteLine($"Invalid packaged assembly: {error.Message}");
    return 1;
}
