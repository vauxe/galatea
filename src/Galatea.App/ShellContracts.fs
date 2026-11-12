namespace Galatea.App

open System

/// Bounds for one shell target. Output limits apply per command.
type ShellLimits =
    { commandBytes: int64
      inputBytes: int64
      bufferedOutputBytes: int64
      observationBytes: int
      waitMilliseconds: int
      sessions: int }

module ShellLimits =
    let defaults =
        { commandBytes = 65_536L
          inputBytes = 65_536L
          bufferedOutputBytes = 64L * 1024L * 1024L
          observationBytes = 65_536
          waitMilliseconds = 60_000
          sessions = 64 }

[<RequireQualifiedAccess>]
type ShellCommandState =
    | Running
    | Exited of exitCode: int
    | Terminated of exitCode: int option
    | Lost of reason: string

[<RequireQualifiedAccess>]
type ShellCaptureState =
    | Complete
    | Incomplete of firstMissingByte: int64 * reason: string

type ShellSnapshot =
    { session: string
      commandState: ShellCommandState
      captureState: ShellCaptureState
      inputClosed: bool
      outputStart: int64
      outputEnd: int64
      output: byte[]
      moreOutput: bool
      ownershipComplete: bool }
