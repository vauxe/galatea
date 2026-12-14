namespace Galatea.Engine

open Microsoft.Win32.SafeHandles
open Galatea.Core

type EditSpan = { oldText: string; newText: string }

[<RequireQualifiedAccess>]
type EditRequest =
    | Create of path: string * content: string
    | Replace of path: string * edits: EditSpan list
    | Delete of path: string

type TextSlice = { text: string; truncated: bool }

type DirListing =
    {
        entries: string list
        truncated: bool
    }

type SearchMatch =
    {
        path: string
        line: int
        text: string
    }

[<Sealed; NoEquality; NoComparison>]
type ModifiedTracker =
    new: unit -> ModifiedTracker
    member internal Record: path: string -> unit
    member Revision: int64
    member Snapshot: unit -> string list

module Workspace =
    /// Returns an owned descriptor for a regular file or directory, never a symlink.
    val openNoFollowUnderRoot: root: string -> relPath: string -> Result<SafeFileHandle, string>
    /// Checks the current path. Use the descriptor API for subsequent I/O.
    val resolveNoFollowUnderRoot: root: string -> relPath: string -> Result<string, string>
    /// The scan limit includes skipped entries. Truncated means more raw entries remained.
    val listDir: root: string -> relPath: string -> maxEntries: int -> Result<DirListing, string>

    val readText:
        root: string ->
        relPath: string ->
        startLine: int option ->
        endLine: int option ->
        maxInlineBytes: int ->
            Result<TextSlice, string>

    /// Filter absolute paths before opening either the scope or a descendant.
    val searchText:
        root: string ->
        relScope: string ->
        pattern: string ->
        maxMatches: int ->
        allowPath: (string -> bool) option ->
            Result<SearchMatch list, string>

    val readSpillOutput:
        filesDir: string ->
        fileId: string ->
        startLine: int option ->
        endLine: int option ->
        maxBytes: int ->
            Result<TextSlice, string>

    val internal saveImage: filesDir: string -> bytes: byte[] -> MediaRef
    val readImage: root: string -> relPath: string -> filesDir: string -> maxBytes: int -> Result<MediaRef, string>
    val edit: root: string -> tracker: ModifiedTracker -> request: EditRequest -> Result<string, string>
