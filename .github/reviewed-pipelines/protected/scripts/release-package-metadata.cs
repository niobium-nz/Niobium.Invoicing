// Read immutable build metadata without loading or running the inspected assembly.
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;


if (args.Length != 1)
    return 1;
try
{
    using FileStream stream = File.OpenRead(args[0]);
    using PEReader pe = new(stream);
    if (!pe.HasMetadata || pe.PEHeaders.CorHeader == null || (ushort)pe.PEHeaders.CoffHeader.Machine != 0xfd1d)
        return 1;
    MetadataReader metadata = pe.GetMetadataReader();
    if (!metadata.IsAssembly || metadata.GetString(metadata.GetAssemblyDefinition().Name) != "Niobium.Invoicing.Server")
        return 1;
    Dictionary<string, string> identity = new(StringComparer.Ordinal);
    HashSet<string> required = ["Commit", "ReleasePublisher", "ReleaseRun", "ReleaseAttempt"];
    const string admission = "InvoiceIdAdmissionContract";
    foreach (CustomAttributeHandle handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
    {
        CustomAttribute attribute = metadata.GetCustomAttribute(handle);
        if (attribute.Constructor.Kind != HandleKind.MemberReference)
            continue;
        MemberReference member = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        if (member.Parent.Kind != HandleKind.TypeReference)
            continue;
        TypeReference type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
        if (metadata.GetString(type.Namespace) != "System.Reflection" || metadata.GetString(type.Name) != "AssemblyMetadataAttribute")
            continue;
        BlobReader blob = metadata.GetBlobReader(attribute.Value);
        if (blob.ReadUInt16() != 1)
            return 1;
        string? key = blob.ReadSerializedString(), value = blob.ReadSerializedString();
        if (key != null && (required.Contains(key) || key == admission))
        {
            if (value == null || value.Length > 80 || !identity.TryAdd(key, value) || blob.ReadUInt16() != 0 || blob.RemainingBytes != 0)
                return 1;
        }
    }
    if (!required.All(identity.ContainsKey))
        return 1;
    // Historical compiled packages have no marker. A supplied marker is
    // supported only for the exact restored application writer contract.
    string storage = "1";
    if (identity.TryGetValue(admission, out string? contractValue))
    {
        if (contractValue != "2")
            return 1;
        storage = contractValue;
    }
    Console.WriteLine("NIOBIUM_RELEASE_METADATA_V2\t" + String.Join('\t',
        new[] { "Commit", "ReleasePublisher", "ReleaseRun", "ReleaseAttempt" }.Select(key => identity[key])) + "\t" + storage);
    return 0;
}
catch (Exception e) when (e is BadImageFormatException or IOException or InvalidOperationException or ArgumentException)
{
    return 1;
}
