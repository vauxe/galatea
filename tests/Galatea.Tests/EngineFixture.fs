module Galatea.Tests.EngineFixture

open System
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading.Tasks
open Expecto

type TempDir() =
    let root = Directory.CreateTempSubdirectory("galatea-engine-")
    member _.Root = root.FullName
    member _.Path(path: string) = Path.Combine(root.FullName, path)

    member this.Dir path =
        let dir = this.Path path
        Directory.CreateDirectory dir |> ignore
        dir

    member this.Write path (text: string) =
        let file = this.Path path
        Directory.CreateDirectory(Path.GetDirectoryName file |> nonNull) |> ignore
        File.WriteAllText(file, text)
        file

    interface IDisposable with
        member _.Dispose() = root.Delete true

let ok result =
    result
    |> Result.defaultWith (fun error -> failtestf "Expected success, got %O" error)

let bytes (text: string) = Encoding.UTF8.GetBytes text
let mode (path: string) = int (File.GetUnixFileMode path)

[<DllImport("libc", ExactSpelling = true)>]
extern int private mkfifo([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, uint32 mode)

let rejectsFifo path (read: unit -> Result<'a, string>) =
    task {
        Expect.equal (mkfifo (path, 0o600u)) 0 "create FIFO"
        let! result = Task.Run(read).WaitAsync(TimeSpan.FromSeconds 5.)
        Expect.isError result "reject FIFO without a writer"
    }
