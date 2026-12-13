namespace Galatea.Engine

[<RequireQualifiedAccess>]
type MemoryScope =
    | User
    | Project of projectId: string

type MemorySnapshot =
    {
        content: string
        sha256: string
        exists: bool
    }

[<RequireQualifiedAccess>]
type MemoryError =
    | Conflict of MemorySnapshot
    | TooLarge
    | Failed of string

module Memory =
    val projectIdForWorkspace: cwd: string -> string
    val read: home: string -> scope: MemoryScope -> Result<MemorySnapshot, string>

    /// None creates a missing file. Some hash compares with the last read, including an empty snapshot.
    val update:
        home: string ->
        scope: MemoryScope ->
        expectedSha256: string option ->
        content: string ->
            Result<MemorySnapshot, MemoryError>
