namespace Galatea.App

module internal LocalFiles =

    let resolve = LocalFilePath.resolve
    let openPath = LocalFileOpen.openPath
    let previewPath = LocalFileOpen.previewPath
    let search = LocalFileSearch.search
    let applyPatchWith = LocalFilePatch.applyPatchWith
    let applyPatch = LocalFilePatch.applyPatch
    let inspectPatch = LocalFilePatch.inspectPatch
