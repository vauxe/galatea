module internal Galatea.App.TerminalIsolationGate

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable

let private within prefix (ns: string) =
    ns = prefix || ns.StartsWith(prefix + ".", StringComparison.Ordinal)

let private opcodes =
    typeof<OpCodes>.GetFields(BindingFlags.Public ||| BindingFlags.Static)
    |> Array.map (fun field ->
        let opcode = field.GetValue(null: obj | null) :?> OpCode
        uint16 opcode.Value, opcode.OperandType)
    |> dict

let violationsInFile path =
    use file = File.OpenRead path
    use image = new PEReader(file)
    let metadata = image.GetMetadataReader()
    let name (handle: StringHandle) = metadata.GetString handle

    let rec definitionNamespace handle =
        let definition = metadata.GetTypeDefinition handle
        let owner = definition.GetDeclaringType()

        if owner.IsNil then
            name definition.Namespace
        else
            definitionNamespace owner

    let forbidden =
        [ "Galatea.Protocol"; "Galatea.App.Common"; "Galatea.Avatar"; "Galatea.Tui" ]

    [
        for handle in metadata.TypeDefinitions do
            let definition = metadata.GetTypeDefinition handle

            if within "Galatea.Terminal" (definitionNamespace handle) then
                let found = System.Collections.Generic.HashSet<string>()

                let inspect ns =
                    if List.exists (fun prefix -> within prefix ns) forbidden then
                        found.Add ns |> ignore

                let rec inspectReference handle =
                    let reference = metadata.GetTypeReference handle
                    inspect (name reference.Namespace)

                    if reference.ResolutionScope.Kind = HandleKind.TypeReference then
                        inspectReference (TypeReferenceHandle.op_Explicit reference.ResolutionScope)

                let provider =
                    { new ISignatureTypeProvider<bool, unit> with
                        member _.GetTypeFromDefinition(_, handle, _) =
                            inspect (definitionNamespace handle)
                            false

                        member _.GetTypeFromReference(_, handle, _) =
                            inspectReference handle
                            false

                        member this.GetTypeFromSpecification(_, (), handle, _) =
                            metadata.GetTypeSpecification(handle).DecodeSignature(this, ())

                        member _.GetPrimitiveType _ = false
                        member _.GetGenericTypeParameter(_, _) = false
                        member _.GetGenericMethodParameter(_, _) = false
                        member _.GetArrayType(_, _) = false
                        member _.GetSZArrayType _ = false
                        member _.GetPointerType _ = false
                        member _.GetByReferenceType _ = false
                        member _.GetPinnedType _ = false
                        member _.GetModifiedType(_, _, _) = false
                        member _.GetGenericInstantiation(_, _) = false
                        member _.GetFunctionPointerType _ = false
                    }

                let rec inspectEntity (handle: EntityHandle) =
                    if not handle.IsNil then
                        match handle.Kind with
                        | HandleKind.TypeDefinition ->
                            inspect (definitionNamespace (TypeDefinitionHandle.op_Explicit handle))
                        | HandleKind.TypeReference -> inspectReference (TypeReferenceHandle.op_Explicit handle)
                        | HandleKind.TypeSpecification ->
                            metadata
                                .GetTypeSpecification(TypeSpecificationHandle.op_Explicit handle)
                                .DecodeSignature(provider, ())
                            |> ignore
                        | HandleKind.MethodDefinition ->
                            let method = metadata.GetMethodDefinition(MethodDefinitionHandle.op_Explicit handle)
                            inspect (definitionNamespace (method.GetDeclaringType()))
                            method.DecodeSignature(provider, ()) |> ignore
                        | HandleKind.FieldDefinition ->
                            let field = metadata.GetFieldDefinition(FieldDefinitionHandle.op_Explicit handle)
                            inspect (definitionNamespace (field.GetDeclaringType()))
                            field.DecodeSignature(provider, ()) |> ignore
                        | HandleKind.MemberReference ->
                            let memberRef =
                                metadata.GetMemberReference(MemberReferenceHandle.op_Explicit handle)

                            inspectEntity memberRef.Parent

                            match memberRef.GetKind() with
                            | MemberReferenceKind.Field -> memberRef.DecodeFieldSignature(provider, ()) |> ignore
                            | _ -> memberRef.DecodeMethodSignature(provider, ()) |> ignore
                        | HandleKind.MethodSpecification ->
                            let spec =
                                metadata.GetMethodSpecification(MethodSpecificationHandle.op_Explicit handle)

                            inspectEntity spec.Method
                            spec.DecodeSignature(provider, ()) |> ignore
                        | HandleKind.StandaloneSignature ->
                            let signature =
                                metadata.GetStandaloneSignature(StandaloneSignatureHandle.op_Explicit handle)

                            match signature.GetKind() with
                            | StandaloneSignatureKind.LocalVariables ->
                                signature.DecodeLocalSignature(provider, ()) |> ignore
                            | _ -> signature.DecodeMethodSignature(provider, ()) |> ignore
                        | _ -> ()

                let attributes handles =
                    for handle in handles do
                        inspectEntity (metadata.GetCustomAttribute(handle).Constructor)

                let genericParameters handles =
                    for handle in handles do
                        let parameter = metadata.GetGenericParameter handle
                        attributes (parameter.GetCustomAttributes())

                        for constraintHandle in parameter.GetConstraints() do
                            let constraint' = metadata.GetGenericParameterConstraint constraintHandle
                            inspectEntity constraint'.Type
                            attributes (constraint'.GetCustomAttributes())

                inspectEntity definition.BaseType
                attributes (definition.GetCustomAttributes())
                genericParameters (definition.GetGenericParameters())

                for interfaceHandle in definition.GetInterfaceImplementations() do
                    let implementation = metadata.GetInterfaceImplementation interfaceHandle
                    inspectEntity implementation.Interface
                    attributes (implementation.GetCustomAttributes())

                for implementationHandle in definition.GetMethodImplementations() do
                    let implementation = metadata.GetMethodImplementation implementationHandle
                    inspectEntity implementation.MethodDeclaration
                    inspectEntity implementation.MethodBody

                for event in definition.GetEvents() do
                    let event = metadata.GetEventDefinition event
                    inspectEntity event.Type
                    attributes (event.GetCustomAttributes())

                for property in definition.GetProperties() do
                    let property = metadata.GetPropertyDefinition property
                    property.DecodeSignature(provider, ()) |> ignore
                    attributes (property.GetCustomAttributes())

                for field in definition.GetFields() do
                    let field = metadata.GetFieldDefinition field
                    field.DecodeSignature(provider, ()) |> ignore
                    attributes (field.GetCustomAttributes())

                for method in definition.GetMethods() do
                    let method = metadata.GetMethodDefinition method
                    method.DecodeSignature(provider, ()) |> ignore
                    attributes (method.GetCustomAttributes())
                    genericParameters (method.GetGenericParameters())

                    for parameter in method.GetParameters() do
                        attributes (metadata.GetParameter(parameter).GetCustomAttributes())

                    if method.RelativeVirtualAddress <> 0 then
                        let body = image.GetMethodBody method.RelativeVirtualAddress
                        inspectEntity (StandaloneSignatureHandle.op_Implicit body.LocalSignature)

                        for region in body.ExceptionRegions do
                            inspectEntity region.CatchType

                        let mutable code = body.GetILReader()

                        while code.RemainingBytes > 0 do
                            let first = code.ReadByte()

                            let opcode =
                                if first = 0xfeuy then
                                    0xfe00us ||| uint16 (code.ReadByte())
                                else
                                    uint16 first

                            match opcodes[opcode] with
                            | OperandType.InlineNone -> ()
                            | OperandType.ShortInlineBrTarget
                            | OperandType.ShortInlineI
                            | OperandType.ShortInlineVar -> code.ReadByte() |> ignore
                            | OperandType.InlineVar -> code.ReadUInt16() |> ignore
                            | OperandType.InlineI8
                            | OperandType.InlineR -> code.ReadUInt64() |> ignore
                            | OperandType.InlineBrTarget
                            | OperandType.InlineI
                            | OperandType.InlineString
                            | OperandType.ShortInlineR -> code.ReadUInt32() |> ignore
                            | OperandType.InlineSwitch ->
                                let count = code.ReadInt32()
                                code.Offset <- code.Offset + count * sizeof<int>
                            | OperandType.InlineField
                            | OperandType.InlineMethod
                            | OperandType.InlineSig
                            | OperandType.InlineTok
                            | OperandType.InlineType -> inspectEntity (MetadataTokens.EntityHandle(code.ReadInt32()))
                            | operand -> failwith $"Unrecognized IL operand {operand}."

                for ns in found do
                    yield $"{name definition.Name} -> {ns}"
    ]
