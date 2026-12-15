module internal Galatea.MonitorLockGate

open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable

let violations (metadata: MetadataReader) =
    let matches (reference: TypeReference) typeNamespace typeName =
        metadata.StringComparer.Equals(reference.Namespace, typeNamespace)
        && metadata.StringComparer.Equals(reference.Name, typeName)

    let isMonitor reference =
        matches reference "System.Threading" "Monitor"

    [
        for handle in metadata.TypeReferences do
            if isMonitor (metadata.GetTypeReference handle) then
                yield "System.Threading.Monitor"

        for handle in metadata.MemberReferences do
            let memberRef = metadata.GetMemberReference handle

            if memberRef.Parent.Kind = HandleKind.TypeReference then
                let owner =
                    metadata.GetTypeReference(TypeReferenceHandle.op_Explicit memberRef.Parent)

                if isMonitor owner then
                    yield "System.Threading.Monitor." + metadata.GetString memberRef.Name
                elif
                    matches owner "Microsoft.FSharp.Core" "Operators"
                    && metadata.StringComparer.Equals(memberRef.Name, "Lock")
                then
                    yield "Microsoft.FSharp.Core.Operators.Lock"
    ]
    |> List.distinct

let violationsInFile path =
    use file = File.OpenRead path
    use image = new PEReader(file)
    violations (image.GetMetadataReader())
