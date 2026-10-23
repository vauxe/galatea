namespace Galatea.App

type internal ShellCommandPlan =
    { program: string
      arguments: string list
      hostWorkingDirectory: string
      terminationIsConclusive: bool }

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess>]
type ShellWorkerLimit =
    | CommandBytes
    | InputBytes
    | BufferedOutputBytes
    | ObservationBytes
    | WaitMilliseconds
    | Sessions

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type ShellWorkerLimitsError =
    | Invalid of ShellWorkerLimit

    member this.Message =
        match this with
        | ShellWorkerLimitsError.Invalid limit -> sprintf "The shell worker limit %A is invalid." limit

type ShellWorkerLimits =
    private
        { maximumCommandUtf8BytesValue: int64
          maximumInputUtf8BytesValue: int64
          maximumBufferedOutputBytesValue: int64
          maximumObservationBytesValue: int
          maximumWaitMillisecondsValue: int
          maximumSessionsValue: int }

module ShellWorkerLimits =

    let tryCreate
        maximumCommandUtf8Bytes
        maximumInputUtf8Bytes
        maximumBufferedOutputBytes
        maximumObservationBytes
        maximumWaitMilliseconds
        maximumSessions
        =
        if maximumCommandUtf8Bytes < 1L || maximumCommandUtf8Bytes > 65_536L then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.CommandBytes)
        elif maximumInputUtf8Bytes < 1L || maximumInputUtf8Bytes > 65_536L then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.InputBytes)
        elif
            maximumBufferedOutputBytes < 1L
            || maximumBufferedOutputBytes > int64 Array.MaxLength
        then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.BufferedOutputBytes)
        elif
            maximumObservationBytes < 1
            || int64 maximumObservationBytes > maximumBufferedOutputBytes
        then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.ObservationBytes)
        elif maximumWaitMilliseconds < 0 then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.WaitMilliseconds)
        elif maximumSessions < 1 then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.Sessions)
        else
            Ok
                { maximumCommandUtf8BytesValue = maximumCommandUtf8Bytes
                  maximumInputUtf8BytesValue = maximumInputUtf8Bytes
                  maximumBufferedOutputBytesValue = maximumBufferedOutputBytes
                  maximumObservationBytesValue = maximumObservationBytes
                  maximumWaitMillisecondsValue = maximumWaitMilliseconds
                  maximumSessionsValue = maximumSessions }

    let maximumCommandUtf8Bytes limits = limits.maximumCommandUtf8BytesValue
    let maximumInputUtf8Bytes limits = limits.maximumInputUtf8BytesValue
    let maximumBufferedOutputBytes limits = limits.maximumBufferedOutputBytesValue
    let maximumObservationBytes limits = limits.maximumObservationBytesValue
    let maximumWaitMilliseconds limits = limits.maximumWaitMillisecondsValue
    let maximumSessions limits = limits.maximumSessionsValue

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
    private
        { sessionValue: string
          commandStateValue: ShellCommandState
          captureStateValue: ShellCaptureState
          inputClosedValue: bool
          outputStartValue: int64
          outputEndValue: int64
          outputValue: byte[]
          moreOutputValue: bool
          ownershipCompleteValue: bool }

module ShellSnapshot =
    let session value = value.sessionValue
    let commandState value = value.commandStateValue
    let captureState value = value.captureStateValue
    let inputClosed value = value.inputClosedValue
    let outputStart value = value.outputStartValue
    let outputEnd value = value.outputEndValue
    let output value = Array.copy value.outputValue
    let moreOutput value = value.moreOutputValue
    let ownershipComplete value = value.ownershipCompleteValue

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type ShellBackendFailure =
    | Refused of reason: string
    | Indeterminate of reason: string

    member this.Message =
        match this with
        | ShellBackendFailure.Refused reason -> "Refused: " + reason
        | ShellBackendFailure.Indeterminate reason -> "Outcome unknown: " + reason

[<RequireQualifiedAccess>]
type ShellOperationState =
    | Absent
    | SessionMissing
    | Queued
    | Applied
    | Refused of reason: string
    | Indeterminate of reason: string
