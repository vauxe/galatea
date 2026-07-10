namespace Galatea.Core

open System.Threading.Tasks

type BlobStore =
    { put: string -> byte[] -> Task<BlobRef>
      get: BlobRef -> Task<byte[] option>
      find: string -> Task<(BlobRef * byte[]) option> }
