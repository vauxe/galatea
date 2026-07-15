namespace Galatea.App

open System.Threading.Tasks
open Galatea.Core

type BlobStore =
    { put: string -> byte[] -> Task<BlobRef>
      get: BlobRef -> Task<byte[] option>
      find: string -> Task<(BlobRef * byte[]) option> }
