module internal Galatea.App.CompanionPackFixture

open System
open System.Buffers.Binary
open System.IO
open System.IO.Compression
open System.Numerics
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open SkiaSharp
open Galatea.Avatar
open Galatea.Terminal

let ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%s" error

let refused result =
    Expect.isError result "external input must be refused"

let manifest =
    """{"schema_version":1,"id":"deepseek","display_name":"Whale","author":"Test Artist","license":"CC BY-NC-SA 4.0","license_file":"LICENSE.txt","model_match":["deepseek","whale"],"canvas":{"width":32,"height":48},"face_rect":{"x":8,"y":4,"width":16,"height":12,"rotation_deg":0},"poses":{"natural":"pose.png"},"faces":{"natural":{"calm_open":"green.png","weary_open":"blue.png","cheerful":"green.png"}},"overlays":{}}"""

let writePng path width height color silhouette =
    use bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul)
    use canvas = new SKCanvas(bitmap)
    canvas.Clear SKColors.Transparent
    use paint = new SKPaint(Color = color)

    if silhouette then
        canvas.DrawRect(SKRect(4.f, 2.f, 28.f, 48.f), paint)
    else
        canvas.Clear color

    use image = SKImage.FromBitmap bitmap
    use data = image.Encode(SKEncodedImageFormat.Png, 100)
    File.WriteAllBytes(path, data.ToArray())

type PackFixture() =
    let root = TestPaths.temporaryPath "m5-pack-"

    do
        Directory.CreateDirectory root |> ignore
        File.WriteAllText(Path.Combine(root, "pack.json"), manifest)
        File.WriteAllText(Path.Combine(root, "LICENSE.txt"), "Test Artist. CC BY-NC-SA 4.0.")
        writePng (Path.Combine(root, "pose.png")) 32 48 (SKColor(220uy, 160uy, 100uy)) true
        writePng (Path.Combine(root, "green.png")) 16 12 SKColors.Lime false
        writePng (Path.Combine(root, "blue.png")) 16 12 SKColors.Blue false

    member _.Root = root
    member _.Load() = CompanionPack.load root |> ok

    member _.Manifest(text: string) =
        File.WriteAllText(Path.Combine(root, "pack.json"), text)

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
