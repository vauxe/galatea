module internal Galatea.StringComparisonGate

open System
open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable

let private instanceMethod =
    SignatureHeader(SignatureKind.Method, SignatureCallingConvention.Default, SignatureAttributes.Instance)

let private isTypeReference (metadata: MetadataReader) (handle: EntityHandle) typeNamespace typeName =
    if handle.Kind = HandleKind.TypeReference then
        let reference = metadata.GetTypeReference(TypeReferenceHandle.op_Explicit handle)

        metadata.StringComparer.Equals(reference.Namespace, typeNamespace)
        && metadata.StringComparer.Equals(reference.Name, typeName)
    else
        false

let violations (metadata: MetadataReader) =
    [
        for handle in metadata.MemberReferences do
            let memberRef = metadata.GetMemberReference handle
            let name = metadata.GetString memberRef.Name

            if
                (name = "StartsWith" || name = "EndsWith")
                && isTypeReference metadata memberRef.Parent "System" "String"
            then
                let mutable signature = metadata.GetBlobReader memberRef.Signature
                let header = signature.ReadSignatureHeader()

                if header.Kind = SignatureKind.Method && header.IsInstance then
                    let encodedSignature () =
                        let bytes = metadata.GetBlobBytes memberRef.Signature
                        $"metadata signature 0x{Convert.ToHexString bytes}"

                    let forbiddenParameters =
                        if header <> instanceMethod then
                            Some(encodedSignature ())
                        else
                            let count = signature.ReadCompressedInteger()

                            if signature.ReadSignatureTypeCode() <> SignatureTypeCode.Boolean || count = 0 then
                                Some(encodedSignature ())
                            else
                                match count, signature.ReadSignatureTypeCode() with
                                | 1, SignatureTypeCode.Char when signature.RemainingBytes = 0 -> None
                                | 2, SignatureTypeCode.String when
                                    signature.ReadByte() = byte SignatureTypeKind.ValueType
                                    && isTypeReference metadata (signature.ReadTypeHandle()) "System" "StringComparison"
                                    && signature.RemainingBytes = 0
                                    ->
                                    None
                                | 1, SignatureTypeCode.String when signature.RemainingBytes = 0 -> Some "string"
                                | 3, SignatureTypeCode.String when
                                    signature.ReadSignatureTypeCode() = SignatureTypeCode.Boolean
                                    && signature.ReadByte() = byte SignatureTypeKind.Class
                                    && isTypeReference
                                        metadata
                                        (signature.ReadTypeHandle())
                                        "System.Globalization"
                                        "CultureInfo"
                                    && signature.RemainingBytes = 0
                                    ->
                                    Some "string, bool, System.Globalization.CultureInfo"
                                | _ -> Some(encodedSignature ())

                    for parameters in Option.toList forbiddenParameters do
                        yield $"System.String.{name}({parameters})"
    ]

let violationsInFile path =
    use file = File.OpenRead path
    use image = new PEReader(file)
    violations (image.GetMetadataReader())
