namespace Galatea.Protocol

open System
open System.IO
open System.Text
open System.Text.RegularExpressions
open Galatea.App.Common

[<Struct>]
type AbsolutePath =
    private
    | AbsolutePath of string

    member this.value = let (AbsolutePath value) = this in value

    static member tryCreate(value: string) =
        if
            not (String.IsNullOrEmpty value)
            && Path.IsPathFullyQualified value
            && not (Seq.exists Char.IsControl value)
        then
            Ok(AbsolutePath value)
        else
            Error "must be an absolute path without control characters."

    static member internal create value =
        AbsolutePath.tryCreate value |> Result.defaultWith (invalidArg (nameof value))

module internal AbsolutePath =
    let private pattern =
        @"^(?:/|[a-zA-Z]:[/\\]|[/\\]{2})[^\u0000-\u001F\u007F-\u009F]*(?![\s\S])"

    let codec =
        JsonCodec.patternedValue pattern JsonCodec.string AbsolutePath.tryCreate _.value

    let refine schemaBase =
        schemaBase
        |> JsonCodec.stringPattern pattern
        |> JsonCodec.tryMap AbsolutePath.tryCreate _.value

[<Struct>]
type ProviderName =
    private
    | ProviderName of string

    member this.value = let (ProviderName value) = this in value

    static member internal pattern = @"^[a-zA-Z0-9_-]{1,64}(?![\s\S])"

    static member tryCreate(value: string) =
        if not (String.IsNullOrEmpty value) && Regex.IsMatch(value, ProviderName.pattern) then
            Ok(ProviderName value)
        else
            Error "must be a 1–64 character ASCII provider identifier."

module internal ProviderName =
    let codec =
        JsonCodec.patternedValue ProviderName.pattern JsonCodec.string ProviderName.tryCreate _.value

    let tryOption = ResultWorkflow.traverseOption ProviderName.tryCreate

[<Struct>]
type ProfileName =
    private
    | ProfileName of string

    member this.value = let (ProfileName value) = this in value

    static member internal pattern = @"^(?!all(?![\s\S]))[a-z0-9][a-z0-9_-]{0,63}(?![\s\S])"

    static member tryCreate(value: string) =
        if not (String.IsNullOrEmpty value) && Regex.IsMatch(value, ProfileName.pattern) then
            Ok(ProfileName value)
        else
            Error "must be a 1–64 character lowercase ASCII identifier and cannot be all."

    static member internal create value =
        ProfileName.tryCreate value |> Result.defaultWith (invalidArg (nameof value))

module internal ProfileName =
    let codec =
        JsonCodec.patternedValue ProfileName.pattern JsonCodec.string ProfileName.tryCreate _.value

[<Struct>]
type GroupHandle =
    private
    | GroupHandle of string

    member this.value = let (GroupHandle value) = this in value

    static member tryCreate value =
        if Galatea.GroupHandle.isValid value then
            Ok(GroupHandle value)
        else
            Error "must be a 1–64 character ASCII identifier and cannot be all."

[<Struct>]
type WorktreeId =
    private
    | WorktreeId of string

    member this.value = let (WorktreeId value) = this in value

    static member internal maximumBytes = 128

    static member internal pattern =
        @"^(?!\.{1,2}(?![\s\S]))[^\s/\\\u0000-\u001F\u007F-\u009F]+(?![\s\S])"

    static member tryCreate(value: string) =
        let valid =
            not (String.IsNullOrEmpty value)
            && Regex.IsMatch(value, WorktreeId.pattern)
            && (try
                    Utf8.byteCount value <= WorktreeId.maximumBytes
                with :? EncoderFallbackException ->
                    false)

        if valid then
            Ok(WorktreeId value)
        else
            Error
                "must be a worktree identifier of at most 128 UTF-8 bytes without whitespace, controls or path separators."

    static member internal create value =
        WorktreeId.tryCreate value |> Result.defaultWith (invalidArg (nameof value))

module internal WorktreeId =
    let codec =
        JsonCodec.patternedValue
            WorktreeId.pattern
            (JsonCodec.utf8String WorktreeId.maximumBytes)
            WorktreeId.tryCreate
            _.value
