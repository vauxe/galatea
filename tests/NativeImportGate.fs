module internal Galatea.NativeImportGate

open System
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable

let violationsInFile path =
    use file = File.OpenRead path
    use image = new PEReader(file)
    let metadata = image.GetMetadataReader()

    let forbidden handle =
        let name = metadata.GetString(metadata.GetModuleReference(handle).Name)
        let name = Path.GetFileName(name.Replace('\\', '/')).TrimStart()

        let library =
            if name.StartsWith("lib", StringComparison.OrdinalIgnoreCase) then
                name.Substring 3
            else
                name

        library.Equals("System.Native", StringComparison.OrdinalIgnoreCase)
        || library.StartsWith("System.Native.", StringComparison.OrdinalIgnoreCase)

    [
        for row in 1 .. metadata.GetTableRowCount TableIndex.ModuleRef do
            let handle = MetadataTokens.ModuleReferenceHandle row

            if forbidden handle then
                yield metadata.GetString(metadata.GetModuleReference(handle).Name)

        for handle in metadata.MethodDefinitions do
            let method = metadata.GetMethodDefinition handle

            if method.Attributes &&& MethodAttributes.PinvokeImpl <> enum 0 then
                let import = method.GetImport()

                if not import.Module.IsNil && forbidden import.Module then
                    yield metadata.GetString import.Name
    ]
