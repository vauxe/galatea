namespace Galatea.App

open System
open System.IO
open System.Text
open Galatea.Core

// The constitution — the required seeded standing given, copied from the role dir into the store once at the first
// startup, then immutable (editing it starts a NEW instance). It is NOT a memory item: memory/ starts empty, and the
// constitution is rendered into the model's SYSTEM message as the standing frame, never auto-furnished as memory.
// Read once at genesis, never re-read after, so editing the role dir between runs can't rewrite an existing instance.
module Genesis =

    let private storeFile (dir: string) = Path.Combine(dir, "constitution.md")

    let private writeDurable (dir: string) (path: string) (text: string) =
        let bytes = Encoding.UTF8.GetBytes text

        let tmp = Path.Combine(dir, ".constitution." + Guid.NewGuid().ToString "N" + ".tmp")

        try
            let writeTemp () =
                use fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                fs.Write(bytes, 0, bytes.Length)
                fs.Flush true

            writeTemp ()
            AtomicFile.create tmp path
        with _ ->
            if File.Exists tmp then
                try
                    File.Delete tmp
                with _ ->
                    ()

            reraise ()

    // Genesis copy: <role>/constitution.md → <dir>/constitution.md, exactly once (iff the store file is absent).
    // A missing role constitution fails loudly rather than starting without one. Idempotent across runs: once the store
    // file exists it is never overwritten, so the role dir is read once and never again.
    let copyConstitution (roleDir: string) (dir: string) : unit =
        let dest = storeFile dir

        if not (File.Exists dest) then
            let src = Path.Combine(roleDir, "constitution.md")

            if not (File.Exists src) then
                failwithf "no %s — the constitution is required to start an instance" src

            Directory.CreateDirectory dir |> ignore
            writeDurable dir dest (File.ReadAllText src)

    // Load the constitution from the store as a single verbatim Text part (the standing frame assemble renders).
    // [] if absent — assemble then furnishes no frame, and renderSystem omits the constitution block honestly.
    let loadConstitution (dir: string) : Part list =
        let p = storeFile dir
        if File.Exists p then [ Text(File.ReadAllText p) ] else []
