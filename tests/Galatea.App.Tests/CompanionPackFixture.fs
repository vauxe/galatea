module internal Galatea.App.CompanionPackFixture

open System
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Threading
open Expecto
open Galatea.App.ImageFixture
open Galatea.Avatar
open Galatea.Terminal

let refused result =
    Expect.isError result "external input must be refused"

let private packManifest (id: string, displayName: string, author: string, license: string) modelMatch geometry assets =
    $$"""{"schema_version":1,"id":"{{id}}","display_name":"{{displayName}}","author":"{{author}}","license":"{{license}}","license_file":"LICENSE.txt","model_match":{{modelMatch}},{{geometry}},{{assets}}}"""

let private whaleManifest =
    packManifest ("deepseek", "Whale", "Test Artist", "CC BY-NC-SA 4.0")

let private smallGeometry =
    """"canvas":{"width":32,"height":48},"face_rect":{"x":8,"y":4,"width":16,"height":12,"rotation_deg":0}"""

let manifest =
    whaleManifest
        """["deepseek","whale"]"""
        smallGeometry
        """"poses":{"natural":"pose.png"},"faces":{"natural":{"calm_open":"green.png","weary_open":"blue.png","cheerful":"green.png"}},"overlays":{}"""

let incrementalManifest =
    whaleManifest
        """["deepseek"]"""
        """"canvas":{"width":288,"height":432},"face_rect":{"x":119,"y":67,"width":64,"height":48,"rotation_deg":31}"""
        """"poses":{"natural":"pose.png"},"faces":{"natural":{"calm_open":"green.png","calm_blink":"blue.png","calm_lip_small":"lip.png","weary_open":"blue.png"}},"overlays":{"sparkle":"green.png"}"""

let private installedManifest id =
    packManifest
        (id, "Fixture", "Test", "MIT")
        $"""["{id}"]"""
        smallGeometry
        """"poses":{"natural":"pose.png","proud":"proud.png","doze":"pose.png"}"""

let manifestPath directory = Path.Combine(directory, "pack.json")

let private writeManifest directory (text: string) =
    File.WriteAllText(manifestPath directory, text)

let writeInstalledPack directory (id: string) color =
    Directory.CreateDirectory directory |> ignore
    let bitmap = RgbaBitmap(32, 48)
    fillRect bitmap (RectF(8.f, 2.f, 28.f, 48.f)) color
    let bytes = png bitmap
    File.WriteAllBytes(Path.Combine(directory, "pose.png"), bytes)
    File.WriteAllBytes(Path.Combine(directory, "proud.png"), bytes)
    File.WriteAllText(Path.Combine(directory, "LICENSE.txt"), "Synthetic test art. MIT.")

    writeManifest directory (installedManifest id)

let writePng path width height color silhouette =
    let bitmap = RgbaBitmap(width, height)

    if silhouette then
        fillRect bitmap (RectF(4.f, 2.f, 28.f, 48.f)) color
    else
        fill bitmap color

    let data = png bitmap
    File.WriteAllBytes(path, data)

type PackFixture() =
    let root = TestPaths.temporaryPath "m5-pack-"

    do
        Directory.CreateDirectory root |> ignore
        writeManifest root manifest
        File.WriteAllText(Path.Combine(root, "LICENSE.txt"), "Test Artist. CC BY-NC-SA 4.0.")
        writePng (Path.Combine(root, "pose.png")) 32 48 (OneImage.Rgba32(220uy, 160uy, 100uy, 255uy)) true
        writePng (Path.Combine(root, "green.png")) 16 12 Colors.lime false
        writePng (Path.Combine(root, "blue.png")) 16 12 Colors.blue false

    member _.Root = root

    member _.Load() =
        CompanionPack.load CancellationToken.None root |> Fixtures.ok

    member _.Manifest(text: string) = writeManifest root text

    interface IDisposable with
        member _.Dispose() = Directory.Delete(root, true)

let zipFiles (entries: (string * byte array * int option) list) =
    use memory = new MemoryStream()

    do
        use archive = new ZipArchive(memory, ZipArchiveMode.Create, true)

        for name, bytes, attributes in entries do
            let entry = archive.CreateEntry name
            attributes |> Option.iter (fun value -> entry.ExternalAttributes <- value)
            use target = entry.Open()
            target.Write(bytes, 0, bytes.Length)

    memory.ToArray()

let packZip (fixture: PackFixture) prefix =
    Directory.GetFiles fixture.Root
    |> Array.map (fun file -> prefix + Path.GetFileName file, File.ReadAllBytes file, None)
    |> Array.toList
    |> zipFiles

let release (bytes: byte array) =
    {
        Id = "deepseek"
        Version = "1.0"
        DisplayName = "DeepSeek"
        Author = "Fixture author"
        Bytes = bytes.LongLength
        ModelMatch = [ "deepseek" ]
        ArchiveUri = Uri "https://example.invalid/pack.zip"
        Sha256 = Convert.ToHexString(SHA256.HashData bytes)
        License = "CC BY-NC-SA 4.0"
    }
