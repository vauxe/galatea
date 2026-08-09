namespace Galatea.App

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
    | RetainedOutputBytes
    | ObservationBytes
    | WaitMilliseconds
    | SessionMilliseconds
    | Requests
    | Sessions

[<RequireQualifiedAccess>]
type ShellWorkerLimitsError = Invalid of ShellWorkerLimit

type ShellWorkerLimits =
    private
        { maximumCommandUtf8BytesValue: int64
          maximumInputUtf8BytesValue: int64
          maximumRetainedOutputBytesValue: int64
          maximumObservationBytesValue: int
          maximumWaitMillisecondsValue: int
          maximumSessionMillisecondsValue: int64
          maximumRequestsValue: int64
          maximumSessionsValue: int }

module ShellWorkerLimits =

    let tryCreate
        maximumCommandUtf8Bytes
        maximumInputUtf8Bytes
        maximumRetainedOutputBytes
        maximumObservationBytes
        maximumWaitMilliseconds
        maximumSessionMilliseconds
        maximumRequests
        maximumSessions
        =
        if maximumCommandUtf8Bytes < 1L || maximumCommandUtf8Bytes > 65_536L then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.CommandBytes)
        elif maximumInputUtf8Bytes < 1L || maximumInputUtf8Bytes > 65_536L then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.InputBytes)
        elif
            maximumRetainedOutputBytes < 1L
            || maximumRetainedOutputBytes > int64 Array.MaxLength
        then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.RetainedOutputBytes)
        elif
            maximumObservationBytes < 1
            || int64 maximumObservationBytes > maximumRetainedOutputBytes
        then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.ObservationBytes)
        elif maximumWaitMilliseconds < 0 then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.WaitMilliseconds)
        elif maximumSessionMilliseconds < 1L then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.SessionMilliseconds)
        elif maximumRequests < 1L || maximumRequests >= int64 Int32.MaxValue then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.Requests)
        elif maximumSessions < 1 then
            Error(ShellWorkerLimitsError.Invalid ShellWorkerLimit.Sessions)
        else
            Ok
                { maximumCommandUtf8BytesValue = maximumCommandUtf8Bytes
                  maximumInputUtf8BytesValue = maximumInputUtf8Bytes
                  maximumRetainedOutputBytesValue = maximumRetainedOutputBytes
                  maximumObservationBytesValue = maximumObservationBytes
                  maximumWaitMillisecondsValue = maximumWaitMilliseconds
                  maximumSessionMillisecondsValue = maximumSessionMilliseconds
                  maximumRequestsValue = maximumRequests
                  maximumSessionsValue = maximumSessions }

    let maximumCommandUtf8Bytes limits = limits.maximumCommandUtf8BytesValue
    let maximumInputUtf8Bytes limits = limits.maximumInputUtf8BytesValue
    let maximumRetainedOutputBytes limits = limits.maximumRetainedOutputBytesValue
    let maximumObservationBytes limits = limits.maximumObservationBytesValue
    let maximumWaitMilliseconds limits = limits.maximumWaitMillisecondsValue
    let maximumSessionMilliseconds limits = limits.maximumSessionMillisecondsValue
    let maximumRequests limits = limits.maximumRequestsValue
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

[<RequireQualifiedAccess>]
type ShellBackendFailure =
    | Refused of reason: string
    | Uncertain of reason: string

[<RequireQualifiedAccess>]
type ShellOperationState =
    | Absent
    | SessionMissing
    | Queued
    | Applied
    | Refused of reason: string
    | Uncertain of reason: string
