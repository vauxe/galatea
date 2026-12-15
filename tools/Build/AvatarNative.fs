module AvatarNative

open System
open System.IO
open System.IO.Compression
open System.Net.Http
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text

let private version = "v29.0.1.1"

let private fileHash path =
    use stream = File.OpenRead path
    SHA256.HashData stream |> Convert.ToHexStringLower

let private verifyHash expected path =
    if fileHash path <> expected then
        invalidOp "wgpu archive SHA256 differs from the reviewed artifact."

let private download url expected archive =
    if not (File.Exists archive) then
        let partial = archive + ".download"

        try
            use client = new HttpClient(Timeout = TimeSpan.FromMinutes 5.)
            let bytes = client.GetByteArrayAsync(url: string).GetAwaiter().GetResult()
            File.WriteAllBytes(partial, bytes)
            verifyHash expected partial
            File.Move(partial, archive)
        finally
            File.Delete partial

    verifyHash expected archive

let private fingerprint repo source settings =
    use hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256

    let add (value: string) =
        hash.AppendData(Encoding.UTF8.GetBytes(value + "\000"))

    for value in settings do
        add value

    let files =
        [|
            yield! Directory.GetFiles(source, "*", SearchOption.AllDirectories)
            Path.Combine(repo, "src/Galatea/Avatar/AvatarAssets.fs")
            yield! Directory.GetFiles(Path.Combine(repo, "src/Galatea/Avatar/Assets/shaders"), "*.wgsl")
            Path.Combine(repo, "tools/Avatar/studio-assets.c")
            Path.Combine(repo, "tools/Avatar/studio-environment.h")
        |]
        |> Array.map (fun path -> Path.GetRelativePath(repo, path).Replace(Path.DirectorySeparatorChar, '/'))

    Array.sortInPlaceWith (fun a b -> StringComparer.Ordinal.Compare(a, b)) files

    for path in files do
        add path
        add (fileHash (Path.Combine(repo, path)))

    hash.GetHashAndReset() |> Convert.ToHexStringLower

let private validCacheLayout repo (output: string) paths =
    // FileInfo.Exists also accepts FIFOs and devices. Check output dir and all entries before opening any of them.
    let args =
        [
            "-c"
            """[ -d "$1" ] && [ ! -L "$1" ] || exit 1; shift; for file do [ -f "$file" ] && [ ! -L "$file" ] || exit 1; done"""
            "avatar-native"
            output
            yield! paths
        ]

    (ProcessRunner.captureResult Threading.CancellationToken.None repo [] "/bin/sh" args).GetAwaiter().GetResult()
    |> Result.isOk

let private replace path write =
    // Replace the directory entry without writing through a cached symlink.
    let temporary = $"{path}.{Guid.NewGuid():N}.tmp"

    try
        write temporary

        if Directory.Exists path && isNull (DirectoryInfo(path).LinkTarget) then
            Directory.Delete(path, true)

        File.Move(temporary, path, true)
    finally
        File.Delete temporary

let private compile repo (source: string) platform archive native (build: string) =
    use zip = ZipFile.OpenRead archive

    let entry =
        zip.GetEntry("wgpu-native-meta/wgpu-native-git-tag")
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp "wgpu archive has no version tag.")

    use tag = new StreamReader(entry.Open())

    if tag.ReadToEnd().Trim() <> version then
        invalidOp "wgpu archive version does not match."

    // ZipFile rejects entries that would escape the destination directory.
    zip.ExtractToDirectory(native, true)

    let run = ProcessRunner.run repo

    if platform = "macos" then
        let library = Path.Combine(native, "lib", "libwgpu_native.dylib")
        run "install_name_tool" [ "-id"; "@rpath/libwgpu_native.dylib"; library ]
        run "codesign" [ "--force"; "--sign"; "-"; library ]

    run
        "cmake"
        [
            "-S"
            source
            "-B"
            build
            "-DCMAKE_BUILD_TYPE=Release"
            if OperatingSystem.IsMacOS() then
                "-DCMAKE_OSX_DEPLOYMENT_TARGET=14.0"
            $"-DWGPU_ROOT={native}"
        ]

    run
        "cmake"
        [
            "--build"
            build
            "--config"
            "Release"
            "--clean-first"
            "--parallel"
            string (max 1 Environment.ProcessorCount)
        ]

let build repo =
    let platform, extension =
        if OperatingSystem.IsLinux() then "linux", ".so"
        elif OperatingSystem.IsMacOS() then "macos", ".dylib"
        else invalidOp "Supported native build hosts: Linux, macOS."

    let architecture =
        match RuntimeInformation.OSArchitecture with
        | Architecture.X64 -> "x86_64"
        | Architecture.Arm64 -> "aarch64"
        | _ -> invalidOp "Supported native build architectures: x64 and ARM64."

    let name = $"wgpu-{platform}-{architecture}-release.zip"

    let url =
        $"https://github.com/gfx-rs/wgpu-native/releases/download/{version}/{name}"

    let expected =
        match name with
        | "wgpu-linux-x86_64-release.zip" -> "95a4d90c071005a98d03eab348beaa6b07e16eb00d1dcdb9f8348f75eb97ec5a"
        | "wgpu-macos-aarch64-release.zip" -> "a5797a37b1adf720bcd5dcffb291edbbd5b7b14be0a3874c28e6393a655a7a3e"
        | _ ->
            Environment.GetEnvironmentVariable "GALATEA_WGPU_SHA256"
            |> Option.ofObj
            |> Option.defaultValue ""

    if expected.Length <> 64 || expected |> Seq.exists (Uri.IsHexDigit >> not) then
        invalidOp $"Set GALATEA_WGPU_SHA256 to a reviewed archive hash for {url}"

    let expected = expected.ToLowerInvariant()
    let dependencies = Path.Combine(repo, "artifacts", "avatar-native")
    let rid = RuntimeInformation.RuntimeIdentifier
    let source = Path.Combine(repo, "src/Galatea/Avatar/Native")

    let inputs =
        fingerprint repo source [ rid; platform; architecture; version; expected ]

    let native = Path.Combine(dependencies, "wgpu-native", rid)
    let build = Path.Combine(dependencies, "gpu-build", rid)
    let output = Path.Combine(dependencies, "gpu", rid)
    let stamp = Path.Combine(output, "build-stamp.txt")
    let libraries = Path.Combine(native, "lib")

    let products =
        [
            build, "libgalatea-avatar-gpu" + extension
            build, "libgalatea-avatar-gpu.a"
            libraries, "libwgpu_native" + extension
            libraries, "libwgpu_native.a"
            build, "studio.bin"
        ]

    let manifest () =
        [|
            inputs
            for _, name in products do
                $"{fileHash (Path.Combine(output, name))}  {name}"
        |]

    let cached =
        try
            let file = FileInfo stamp
            let paths = stamp :: [ for _, name in products -> Path.Combine(output, name) ]

            if file.Exists && file.Length <= 1024L && validCacheLayout repo output paths then
                let saved = File.ReadAllLines stamp
                saved.Length = products.Length + 1 && saved[0] = inputs && saved = manifest ()
            else
                false
        with
        | :? IOException
        | :? UnauthorizedAccessException -> false

    if cached then
        printfn "Avatar native cache hit: verified inputs and all five outputs in %s" output
    else
        if not (isNull (FileInfo(output).LinkTarget)) || File.Exists output then
            File.Delete output

        Directory.CreateDirectory output |> ignore
        let archive = Path.Combine(dependencies, name)
        download url expected archive
        compile repo source platform archive native build

        for directory, name in products do
            let path = Path.Combine(directory, name)

            let path =
                if File.Exists path then
                    path
                else
                    Path.Combine(directory, "Release", name)

            replace (Path.Combine(output, name)) (fun temporary -> File.Copy(path, temporary))

        replace stamp (fun temporary -> File.WriteAllLines(temporary, manifest ()))
        printfn "Built %s/%s wgpu renderer under %s" platform architecture output
