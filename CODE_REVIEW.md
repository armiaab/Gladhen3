# Gladhen3 code review

Review date: 2026-11-19

Scope: tracked C#, XAML, C++, project/manifest files, build scripts, and the current working-tree changes. Generated `obj`/`bin` output and packaged artifacts were excluded from the source assessment.

## Original verification (2026-11-19)

- `dotnet build Gladhen3.csproj --no-restore` (Debug): passed with 0 warnings and 0 errors.
- Release compilation reached MSIX creation, then package signing failed with `APPX1204`/SignTool internal error in this environment.
- `dotnet build Gladhen3.sln` could not build the native shell extension because the environment lacks `VCTargetsPath\\Microsoft.Cpp.Default.props`.
- NuGet vulnerability lookup could not reach `https://api.nuget.org/v3/index.json`; dependency advisories still need to be checked in CI.
- No maintained test project is present in the repository. The project only references a removed/excluded `Gladhen3.Tests` tree.

## Resolution (2026-11-20)

| Finding | Status |
| --- | --- |
| Pipe framing / startup / interleaving | Fixed. `Services/ActivationProtocol.cs` reads header and body with `ReadExactlyAsync`, rejects bad UTF-8; `App` queues activations until the window exists and drains them one batch at a time after `MainWindow.InitialLoad`. Verified live: a launch racing the first instance's startup was received and added. |
| Settings load race | Fixed. `AppSettings.Load()` is synchronous, size-capped, and runs in `OnLaunched` before the window. |
| Picker exceptions | Fixed. The three add-file handlers go through `PickAndAddFilesAsync`, which catches. |
| Save/estimate on mutable UI objects | Fixed. Rows are cloned and settings are copy-on-write; workers pin their snapshot (`AppSettings.Pin`). Copy-aside on overwrite also updates pending snapshots. |
| Unbounded inflation / image limits | Fixed (Normalize part in the follow-up). Adler-32 pass streams through `InflateBounded` (1 GiB cap, no buffer); Flate images are measured against `/Width`×`/Height` before PDFsharp unfilters them; PDF-service decodes capped at 16384² pixels. Normalize still parses page and form content without bounded inflation; see follow-up finding 1. Page-count caps were not added. |
| Settings dialog success before persistence | Fixed. Button deferral, save to a clone, swap only on success; the caller reports failure after the dialog closes. |
| Reserved device names | Fixed. Matched on the part before the first dot (trailing spaces trimmed), plus `CONIN$`, `CONOUT$`, superscript COM/LPT. |
| Section rename undo | Fixed. State captured on focus, pushed on lost focus if the name changed. |
| Reverse with one selected page | Fixed for select mode (a tick narrows the command, as Normalize does). One page clicked outside select mode still means "all pages", by design. |
| Viewer CTS / document cleanup | Fixed (upload-cancellation part in the follow-up). CTS cancelled and disposed on every replacement. `Windows.Data.Pdf.PdfDocument` has no Close/Dispose (only its pages do, and they are disposed), so dropping it is the release. Cancellation during bitmap upload still skips explicit bitmap/source disposal; see follow-up finding 3. An automated rapid-navigation UI test remains open. |
| Concurrent PDFsharp access | Fixed. `ImageJob.Prepare` (the PDFsharp read) runs under a document lock; decode/encode stays parallel. |
| Native codec isolation | Not done (needs an out-of-process host). JPX and JBIG2 output is now checked against its header size; unknown filters are refused. |
| Model/spec bounds | Fixed (decode size and normalisation in the follow-up). `OrientationModelSpec.IsWithinBounds` caps input edges at 2048 and checks finite values/non-zero std; spec files are capped at 64 KB and sizes read from the model are bounded. Derived decode sizes and normalization results can still exceed safe bounds; see follow-up finding 2. |
| URI commas | Fixed. Raw query split first, each part decoded once with `Uri.UnescapeDataString`. Verified live with `second, with comma.pdf`. |
| Shell-extension fallback | Fixed. Root fallback removed, ARM64 no longer points at x64 output; packaging builds fail if the matching DLL is missing. |
| Tests | Added `tests/Gladhen3.Tests` (79 tests), `benchmarks/Gladhen3.Benchmarks`, and `.github/workflows/ci.yml`. |

Not done: the reducer/state-layer refactor, the rope/index-map structure, and a single operation queue (structural items 1, 2, 5).

## Follow-up review (2026-11-20)

Scope: the fixes in `e24d514` and subsequent commits through `db3964b`, plus the working-tree manifest version change. The three findings below are now fixed; see the follow-up resolution after them. The original findings are retained afterward as historical context; their current status is recorded in the resolution table above.

### Verification

- `dotnet test tests/Gladhen3.Tests/Gladhen3.Tests.csproj --no-restore --verbosity minimal`: passed, 79 tests, 0 failures, 0 skipped.
- `dotnet build Gladhen3.csproj --no-restore -c Release -p:Platform=x64 -p:GenerateAppxPackageOnBuild=false -p:AppxPackageSigningEnabled=false --verbosity minimal`: passed with 0 errors and 1 warning about missing `mspdbcmf.exe` for symbol packaging. The build also produced an unsigned x64 MSIX despite the package-generation flag; installation and signing were not tested.
- A temporary probe using the linked application sources confirmed the model-validation gaps and unbounded PDF content inflation described below. It used a 16 MiB inflated payload; it did not attempt the oversized bitmap allocation.
- Viewer cancellation was assessed from control flow; no interactive rapid-navigation reproduction was performed.

### 1. [P1] Normalize still inflates PDF page and form content without a limit

Locations: `Services/TextLayerOrientation.cs:57` and `Services/TextLayerOrientation.cs:185`.

`TextLayerOrientation.Read` calls `ContentReader.ReadContent(page)`, and the form walker passes `xobject.Stream.UnfilteredValue` to the parser. Both paths let PDFsharp inflate content without passing through `PdfService.InflateBounded`. Normalize reaches this code through `OrientationDetector.ReadTextLayer`, so the new save/image guards do not protect this operation.

Reproduction: a page content stream containing 16 MiB of spaces compressed to 16,317 bytes. Reading its text layer succeeded and allocated 50,362,632 bytes on the calling thread. Larger compressed payloads can exhaust memory before orientation detection finishes; the form-depth limit does not bound stream size.

Required fix: enforce decoded-byte limits before parsing page and form content, including filter chains and the combined page-content size. Skip text-layer analysis cleanly when a limit is exceeded. Add regression coverage through the text-layer reader itself, rather than testing only the bounded-inflate helper.

### 2. [P2] Model bounds allow excessive intermediate bitmaps and infinite tensor inputs

Locations: `Services/OrientationModels.cs:136` and `Services/ImageOrientationModel.cs:25` (decode sizing), plus `Services/ImageOrientationModel.cs:102` (normalization).

`IsWithinBounds` accepts any positive finite `CropShare` up to 1, but preprocessing divides by it before setting the WIC decode dimensions. With the default 224-pixel input and `CropShare = 0.001`, a square source requests a 224,000 × 224,000 bitmap: 200,704,000,000 bytes as BGRA. The 2048-pixel model-input cap does not constrain this intermediate allocation. Source aspect ratio can increase the long edge further. Normalization can therefore fail or exhaust memory even though the spec passed validation.

The finite-value checks also do not guarantee finite arithmetic. The probe confirmed that `Scale = float.MaxValue` passes validation and that a white pixel produces three infinite tensor inputs in `BgraPicture.Fill`.

Required fix: validate the calculated decode dimensions and pixel/byte count before invoking WIC, use checked conversions, and constrain normalization parameters or reject non-finite normalized results. Add tests for small positive crop ratios, extreme source aspect ratios, and finite parameters whose arithmetic overflows.

### 3. [P2] Viewer cancellation during bitmap upload skips explicit disposal

Location: `MainWindow.Viewer.cs:364`.

`RenderViewerPageAsync` creates a `SoftwareBitmapSource`, then awaits `source.SetBitmapAsync(bitmap).AsTask(cancellationToken)` before disposing the bitmap. Navigating away or closing the viewer during that await can throw `OperationCanceledException`, bypassing both `bitmap.Dispose()` and the later stale-source disposal. The outer handler catches cancellation, but neither local resource is released explicitly on that path. Repeated navigation can retain substantial unmanaged bitmap memory until finalization.

Required fix: give the bitmap a `using`/`finally` lifetime and dispose the new source on every failure or cancellation path, transferring ownership only after it becomes `ViewerImage.Source`. Add a rapid-navigation test that cancels while bitmap upload is pending and checks resource cleanup.

## Follow-up resolution (2026-11-20)

Each finding below was checked against the code before it was changed. All three were real.

| Finding | Status |
| --- | --- |
| 1. Normalize inflates content without a limit | Fixed. `TextLayerOrientation` no longer lets PDFsharp unfilter page or form content. Its walker decodes every content stream itself, charged against one 32 MiB allowance per page (`MaxContentBytes`) that covers `/Contents` arrays and every form draw, so a small form drawn thousands of times counts too. Flate goes through `InflateBounded`; ASCIIHex/ASCII85 only shrink; LZW and RunLength are admitted only when their worst-case expansion fits; anything else (and Flate with a predictor, which content streams practically never use) is refused. A refusal is a `ContentReaderException`, which the detector already treats as "unparsable: read the pixels instead", so Normalize carries on with the model. Covered by `TextLayerLimitTests`, which call the reader itself (the review's 16 MiB-of-spaces payload included). |
| 2. Model bounds allow huge bitmaps / infinite inputs | Fixed, differently from the suggestion. Rejecting oversized decode sizes would also have failed legitimate pages, since the source's aspect ratio stretches the decode with the *default* spec (a long receipt in Crop mode). `BgraPicture.DecodeSize` instead caps the decode at 8192 px on an edge and 16 Mpx (64 MB BGRA). `Fill` samples relative to the picture, so a capped decode only costs detail. `IsWithinBounds` now also requires the normalisation of pixel values 0 and 255 to be finite. The mapping is linear, so that covers every pixel, and `Fill` uses the same `Normalise` method. Covered by `ModelDecodeSizeTests` and new cases in `OrientationModelSpecTests`. |
| 3. Viewer cancellation skips disposal | Fixed. The bitmap is disposed in a `using` on every path. The new `SoftwareBitmapSource` is disposed in a `finally` unless ownership passed to `ViewerImage.Source`. No automated rapid-navigation UI test exists; this was verified by reading the control flow, not by running the app. |

Performance/UX items acted on:

- **Save busy state (real bug).** Confirmed: `UpdateUIState` re-enabled Save on any edit during a save, and Extract never checked. Overlapping saves could write the same destination or copy a source aside twice. Every save and extract now goes through one `TryBeginSave`/`EndSave` guard, and `UpdateUIState` respects it. The review's claim that a second save also breaks the busy bar was wrong: `SetBusy` is reference-counted. Progress and cancellation are not done.
- **Collection maintenance (measured O(N²)).** `DocumentItems_CollectionChanged` now only invalidates the page cache. Section summaries and the estimate run once per burst through the dispatcher queue: once per synchronous bulk edit (reverse, remove, undo) and once per 100-row import chunk. `HasSections` is also no longer scanned on every move event. This is the review's "refresh per 100 rows" case, without adding an update scope at every call site. The views' own per-item cost from `ReplaceAllDocumentItems` remains.

Not done; still recommendations: viewport-driven thumbnails, save progress/cancellation, saved-revision tracking, estimate caching and the forced GCs, viewer preview-before-render, and scope-labelled commands. Each is a feature with UI to verify by hand, not a defect.

Verification: `dotnet test tests/Gladhen3.Tests` passed 96 of 96 (79 before). The Release x64 app build and the benchmark build succeeded with no warnings. The app was not run interactively for these changes.

## Performance and user-experience review (2026-11-20)

Scope: import, bulk page edits, thumbnails, estimates, viewer navigation, save feedback, and command scope. These are recommendations, not implemented changes. User impact is inferred from the code except for the measurements explicitly described below; no interactive UI timing or usability session was performed.

### Priorities users are most likely to notice

| Order | Improvement | What the user notices |
| --- | --- | --- |
| 1 | Batch collection maintenance during import and bulk edits | Large PDFs appear sooner; reverse, split, and remove cause fewer freezes. |
| 2 | Load visible thumbnails first, with bounded caching and cancellation | Previews appear where the user scrolls; less background work and memory growth. |
| 3 | Give saves progress, cancellation, and a consistent busy state | The user can distinguish a long save from a stalled operation and cannot accidentally start overlapping saves. |
| 4 | Track which edits a completed save contains | Editing during a save no longer leaves the user unsure whether the newest changes reached disk. |
| 5 | Cache estimate work and avoid repeated forced collections | Fewer CPU bursts and possible pauses while editing or changing output sections. |
| 6 | Show a quick preview before a full viewer render | Paging feels faster and the page area spends less time blank. |
| 7 | Make command scope visible and consistent | Fewer surprises when one selected page causes an operation to affect the whole document. |

### Measurement: repeated collection maintenance is the clearest bottleneck

Locations: `MainWindow.xaml.cs:218`, `MainWindow.xaml.cs:233`, `MainWindow.xaml.cs:505`, `MainWindow.Pages.cs:75`, and `MainWindow.Sections.cs:103`.

Every added row raises `CollectionChanged`. That handler calls `UpdateSectionSummaries`, which splits the entire current list, then `ScheduleEstimate`, which rebuilds the invalidated `Pages` cache. The 100-row import chunks only yield to the dispatcher: they do not batch this maintenance. `ReplaceAllDocumentItems` also clears and re-adds every row synchronously during bulk edits. The repeated scans and temporary lists make these paths approximately O(N²), even when there are no section dividers. The bound views also receive every individual change.

A temporary Release probe reproduced `ObservableCollection` notifications plus the two data operations: `PdfSection.Split` and rebuilding the page list. It compared refreshing after each add with refreshing after every 100 adds. Items were allocated before timing; results below are median elapsed times from three runs after an initial warmup. No XAML, file I/O, rendering, dispatcher delays, timer handling, or selection restoration was included. Allocations are cumulative managed allocations, not peak resident memory.

| Rows | Per-row refresh | Refresh per 100 rows | Per-row allocations | Batched allocations |
| --- | ---: | ---: | ---: | ---: |
| 1,000 | 78.31 ms | 0.18 ms | 14.63 MiB | 0.24 MiB |
| 5,000 | 369.91 ms | 3.11 ms | 381.97 MiB | 4.39 MiB |
| 10,000 | 1,827.63 ms | 15.21 ms | 1,522.23 MiB | 16.39 MiB |

These measurements demonstrate the cost of the refresh pattern; they are not an end-to-end app speedup claim. Machine load, JIT tiering, and GC affect these short runs. Existing stored BenchmarkDotNet reports were `Dry` jobs with one iteration and no error estimates, so those reports alone do not establish steady-state performance.

The existing split benchmark was also rerun with warmup and repeated measurements:

`dotnet run -c Release --no-restore --project benchmarks/Gladhen3.Benchmarks -- --filter '*SectionBenchmarks.Split*' --job short --warmupCount 3 --iterationCount 5 --launchCount 1`

| Pages | Mean per split | Reported error (99.9% CI half-width) | Managed allocations per split |
| --- | ---: | ---: | ---: |
| 100 | 1.250 microseconds | 0.0205 microseconds | 3.95 KiB |
| 10,000 | 118.315 microseconds | 4.0839 microseconds | 375.63 KiB |

Both benchmark cases completed successfully on .NET 8.0.31 x64. The fixture includes a divider every ten pages, unlike the no-divider collection probe above; these are separate workloads. A single split is inexpensive, while repeating whole-list maintenance thousands of times accumulates work and allocations. This prioritizes batching over micro-optimizing one split call. Results are in `BenchmarkDotNet.Artifacts/results/Gladhen3.Benchmarks.SectionBenchmarks-report-github.md` (ignored build output).

Recommendation: add an update scope that invalidates caches once, defers section summaries and estimate scheduling until the batch finishes, and restores selection once. Keep UI-friendly chunking for imports. Use an appropriate collection-update strategy for the WinUI views; merely suppressing the application's handler does not remove the views' own per-item costs. For reorders, compare applying moves with a controlled reset and explicitly preserve scroll position, focus, and viewer identity. This is a smaller first step than replacing the document representation with a rope.

Validation: measure actual import and reverse/split/remove on 1,000- and 10,000-page documents, including time to the first usable page, longest UI-thread stall, total allocations, and selection/scroll preservation.

### Load thumbnails according to the viewport

Locations: `MainWindow.xaml.cs:517`, `MainWindow.xaml.cs:561`, `MainWindow.xaml.cs:581`, and `Models/DocumentItem.cs` (`Thumbnail`).

The lists use virtualizing panels, but thumbnail production is eager: each import starts work for every image and PDF page. A PDF group's pages render sequentially from the beginning. Scrolling to page 900 therefore does not prioritize page 900. Each row retains its bitmap, there is no explicit cache budget or cancellation when rows are removed, and the six-slot semaphore belongs to one import rather than the window. Multiple imports can exceed that concurrency in aggregate. At 200 × 283 pixels, one uncompressed BGRA preview is about 221 KiB; thousands of resident previews can be substantial, although actual WinUI residency was not measured.

Recommendation: use one window-owned thumbnail scheduler, prioritize visible rows plus a small prefetch range, deduplicate requests, cancel obsolete requests, and impose a bitmap-memory budget with eviction. Share PDF loading within that scheduler and explicitly release evicted resources. Keep the existing virtualizing panels. Validate by jumping to the end of a large scan, scrolling quickly, deleting pages during loading, and importing another file while previews are still being generated.

### Make save progress and busy state dependable

Locations: `MainWindow.xaml:1257`, `MainWindow.xaml.cs:109`, `MainWindow.xaml.cs:751`, `MainWindow.Sections.cs:511`, and `Services/PdfService.cs:57`.

Saving currently exposes an indeterminate busy bar and a general status, or an output-file count for split saves. The PDF builder exposes neither progress nor cancellation. On a large image-heavy document, the user cannot tell which phase is active or stop an unwanted save. Also, `UpdateUIState` unconditionally enables Save whenever pages exist, so an edit such as duplicate/remove can re-enable it during an active save; disabling the button in `SaveItemsAsync` is not a persistent operation guard.

Recommendation: maintain an explicit active-save state shared by all save/extract entry points, and either queue or reject additional save requests consistently. Report stages and processed counts, such as preparing images, assembling pages, and writing the file. Allow cancellation between safe units of work and before replacing the destination; retain the existing temporary-file commit behavior. If the final commit cannot be cancelled, say that briefly. Prefer a nonmodal completion message with Open PDF/Open folder actions for successful saves, while keeping overwrite and recovery decisions explicit.

Validation: start a save, duplicate/remove a page, and attempt another save or extract; check cancellation before commit leaves the existing destination intact. Confirm output-file and processing-stage progress remain understandable for a multi-section save.

### Show whether the latest edits have been saved

Locations: `MainWindow.xaml.cs:768`, `MainWindow.xaml.cs:772`, `MainWindow.Sections.cs:547`, and `MainWindow.xaml.cs:1163`.

Snapshots correctly allow editing to continue while a save runs. However, the later success message does not distinguish the saved snapshot from newer edits. A user can rotate a page during a long save, see success, and close the app believing that rotation was included. There is no document revision/saved-revision indication in these paths, and window closure does not check for unsaved edits.

Recommendation: track document and save revisions, including settings that affect output, and identify the revision used by each save. Keep a visible unsaved-changes indication if editing continues during the save. Treat extracting a selection separately from saving the complete document, and account for partial failures in split saves. Offer Save/Discard/Cancel on close when meaningful unsaved edits remain; do not mark newer edits saved just because an older snapshot completed.

Validation: edit during a save, save only a selection, and partly fail a split save. Check that the current document is marked saved only when the relevant output actually contains its current state.

### Reuse estimates and investigate forced GC pauses

Locations: `MainWindow.xaml.cs:233`, `MainWindow.xaml.cs:269`, `Services/PdfService.cs:633`, `Services/PdfService.cs:676`, `Services/PdfService.cs:757`, `Services/PdfService.cs:1360`, and `Services/PdfService.cs:1413`.

The 500 ms debounce and three-sample limit are useful, but each estimate starts fresh. With compression enabled, it can reopen each source PDF and re-encode sample images after section/order edits. A pause during a long import can start an estimate that the next batch cancels. Cancellation is checked between units, so an already-running decode/encode can continue while a replacement estimate starts. Source profiling above 32 MiB also forces a blocking generation-2 GC and waits for finalizers; image recompression forces collections before and after its parallel pass. These are process-wide collections and can affect UI responsiveness even when requested on a worker thread. No GC pause trace was captured in this review.

Recommendation: cache source metadata/profiles and sample results using file identity/change metadata plus relevant output settings, while accounting for selected-page coverage and image placement size. Reuse measurements after reordering, aggregate them again after splitting, pause estimates during bulk import/save, and bound estimate workers so obsolete work cannot pile up. Measure the peak-memory and pause tradeoff before removing forced collections; prefer explicit buffer lifetimes and byte budgets. Keep estimates visibly approximate, especially when the size-based fallback is used.

Validation: count PDF opens and encoder invocations while repeatedly splitting/reordering the same document; capture allocation and GC pause traces during simultaneous editing and estimation. Include scanned PDFs and photos: the current build benchmark uses generated vector-only pages and default uncompressed output, so it does not exercise those expensive paths.

### Make viewer navigation feel immediate

Locations: `MainWindow.Viewer.cs:197`, `MainWindow.Viewer.cs:275`, and `MainWindow.Viewer.cs:383`.

Navigation clears the current image before measuring and rendering its replacement. Image pages are opened once for measurement and again for rendering. PDF documents are cached, but rendered pages are not, so returning to a page repeats rendering. The user sees a blank page area while this work completes. This is separate from the cancellation/disposal defect in follow-up finding 3.

Recommendation: cache measured dimensions, display the destination's existing thumbnail immediately, and replace it with the sharp render when ready. Add a small byte-bounded cache of adjacent rendered pages if measurements justify it, and deduplicate concurrent render requests. Cache keys must include source version, page number, rotation, and render resolution. Preserve cancellation/version checks and dispose evicted bitmaps. Validate repeated Previous/Next, fast keyboard navigation, zooming, and rotation while a render is pending.

### Make the affected pages explicit before a command runs

Locations: `MainWindow.Pages.cs:105`, `MainWindow.Pages.cs:299`, `MainWindow.Normalize.cs:36`, and `Strings/en-US/Resources.resw:1018`.

Rotate/remove honor a single selected page, while Reverse and Normalize in ordinary selection mode treat one selected page as a request for every page. Select mode changes that interpretation. This is documented as intentional behavior, but a generic label such as Reverse order or Normalize orientation does not reveal the scope at the point of use.

Recommendation: show contextual labels or scope text, such as Normalize selected page, Normalize all 120 pages, and Reverse selected 8 pages. Offer an explicit all-pages action if preserving the current single-click-as-focus convention. Make tooltips, keyboard commands, context menus, and the viewer agree, and update both supported languages. Validate no selection, one selection, multiple selections, select mode, and viewer-open cases.

## Original findings that can break behavior (2026-11-19)

### High: named-pipe IPC assumes one read returns the complete frame

`App.xaml.cs:144-155` calls `ReadAsync` once for the four-byte length and once for the payload. A stream read is allowed to return fewer bytes than requested, including for named pipes. A fragmented frame is discarded, so Explorer/context-menu launches and second-instance file opens can silently lose files. Use `ReadExactlyAsync` (or a loop) for both the header and payload, and reject malformed UTF-8 explicitly.

The pipe listener is also started before `MainWindow` is constructed (`App.xaml.cs:118-123`). A second launch during that startup window is accepted and then dropped because `_mainWindow` is still null. Queue pending activations until the window exists. Serialize activation batches so multiple launches cannot interleave `AddFilesFromPaths` and undo history.

### High: settings load races the first document load and first save

`MainWindow.xaml.cs:61` starts `AppSettings.LoadAsync()` fire-and-forget. The path constructor starts loading documents immediately, and the estimate can run using defaults before persisted compression/paper settings arrive. There is no reschedule after settings finish, so the displayed estimate may remain wrong. A user can also open Settings and save before the load completes; the late load can overwrite the newly selected values.

Create an awaited initialization phase (load settings before enabling document operations), or gate all commands behind a single initialization task. Recompute the estimate after settings load.

### High: file-picker exceptions can escape `async void` event handlers

`MainWindow.xaml.cs:434-486` does not catch exceptions from `PickMultipleFilesAsync`. Picker/COM failures therefore escape the event boundary and can reach the global unhandled-exception handler. Wrap picker creation and invocation in the same user-facing error path used by `AddFilesAsync`.

### High: save runs against mutable UI objects

`SaveItemsAsync`/`SaveSectionsAsync` pass `DocumentItem` references into `Task.Run` (`MainWindow.xaml.cs:847-848`, `MainWindow.Sections.cs:554-555`) while page commands, normalization, and settings remain usable. Rotations, source paths, ordering, and compression settings can change during the build, producing an output that represents no single UI state. Snapshot an immutable save plan (items, rotation, source path, and settings) before starting the worker, or disable mutations and settings for the duration.

The same issue affects the estimate worker, which reads mutable `DocumentItem` instances and global `AppSettings.Current` from a background thread.

### High: unbounded PDF stream inflation permits resource exhaustion

`PdfService.cs:353-408` inflates arbitrary Flate streams into a `MemoryStream` with no decompressed-size limit. A small PDF stream can expand until memory is exhausted while saving. `ImageJob.Prepare` and image decoding have similar exposure to huge dimensions. Enforce hard limits on decoded stream bytes, image pixel count, page count, and total pages processed; fail the affected item cleanly when a limit is exceeded.

### Medium: settings dialog reports success before asynchronous persistence completes

`Dialogs/SettingsDialog.xaml.cs:468-512` handles `ContentDialog_PrimaryButtonClick` as `async void` without obtaining a button-click deferral. The dialog/caller can complete and display “settings saved” before `SaveAsync` finishes; a write failure is reported only afterward, and the in-memory settings remain changed. Use `args.GetDeferral()`, await the write before allowing the dialog to close, and restore the previous snapshot on failure.

### Medium: section names can produce invalid Windows device filenames

`Models/PdfSection.cs:89-103` only rejects exact reserved stems (`CON`, `PRN`, etc.). Windows reserves those device names with extensions too, so names such as `CON.report` become `CON.report.pdf` and can fail to save. Check the portion before the first dot against the reserved-name set (including `CONIN$`/`CONOUT$`) after sanitizing.

### Medium: section renames are absent from undo history

The section text binding mutates `DocumentItem.SectionName`, but `SectionName_LostFocus` (`MainWindow.Sections.cs:376-387`) never records a pre-edit state. “Undo” therefore does not undo a rename, despite the README promising undo for every edit. Capture on focus and push only if the name changed.

### Medium: reversing one selected page reverses the whole document

`MainWindow.Pages.cs:317-341` treats fewer than two selected pages as “no selection”. Selecting exactly one page and invoking Reverse therefore reverses every section. Treat a single explicit selection as a no-op (or clearly define that command as all-pages) instead of silently changing unrelated pages.

### Medium: viewer cancellation/resource cleanup is incomplete

`MainWindow.Viewer.cs:103-116` clears cached `PdfDocument` tasks without explicitly closing the documents they returned. `_viewerLoadCts` is also replaced/cancelled without disposal; Release builds report analyzer warning CA1001 for this field. Close/dispose completed documents and dispose each CTS after its operation finishes. The same cache cleanup issue exists in `OrientationDetector.Dispose` (`Services/OrientationDetector.cs`), which clears Windows PDF documents without closing them.

The viewer file itself contains a TODO acknowledging unresolved render races (`MainWindow.Viewer.cs:22`). Keep the version/token checks, but add an automated rapid-navigation test and make ownership of the active render/document explicit.

### Medium: PDF image recompression reads PDFsharp objects concurrently

`PdfService.cs:1397-1419` runs `ImageJob.Prepare`/`Recompress` for many jobs in parallel. PDFsharp document internals and stream decompression are not documented as thread-safe; concurrent access to dictionaries/streams can corrupt data or throw intermittently. Parallelize only independent byte decoding after first copying immutable stream bytes, or protect PDFsharp access with a document-level lock.

## Security and trust-boundary concerns

### Native codec plugins execute inside the app

`Services/NativeImageCodec.cs` loads user-provided DLLs and calls unmanaged function pointers in-process. A malformed or hostile codec can crash the app, corrupt memory, or execute with the user’s full rights. The UI warning is useful but is not isolation. Prefer an out-of-process codec worker with a narrow IPC protocol, or require signed/allow-listed plugins. If in-process loading remains, remove unsupported filters or validate every output format, including JPX/JBIG2; those paths are size/shape checked but not actually decoded (`NativeImageCodec.Validate`).

### Untrusted models/configuration need bounds

`OrientationModels.ReadSpec` validates array lengths and positive dimensions but does not cap width/height, `CropShare`, `Scale`, or standard deviations. A crafted ONNX sidecar can request enormous allocations or produce NaN/Infinity tensors. Add finite-value checks and conservative dimension/pixel limits before calibration or execution. Bound the settings JSON size before reading it.

### Protocol parsing breaks filenames containing commas

The shell extension percent-encodes each path and joins paths with commas (`Interop/ShellExtension.cpp:240-259`). `App.ParseGladhenUri` runs `HttpUtility.ParseQueryString` before splitting the `files` value, so `%2C` is decoded to `,` and a filename containing a comma is split into multiple paths. Parse the raw query value, split first, then URL-decode each element; add a round-trip test for commas, Unicode, `%`, `&`, and `?`.

### Packaging fallback can ship the wrong/missing shell extension

`Gladhen3.csproj` falls back to `$(SolutionDir)ShellExtension.dll` when architecture-specific native output is absent. The tracked source does not contain that root binary; local artifacts show the root fallback is x64. A clean x86 build can therefore omit the extension or copy an x64 DLL into an x86 package. Make the native build a required dependency and fail if the architecture-matched DLL is missing; never use a cross-architecture fallback.

## Structural and algorithm improvements

1. Move page editing into an immutable state/reducer layer. Keep `MainWindow` as a projection and command dispatcher. This makes undo, section naming, viewer position, and save snapshots deterministic.
2. Replace repeated full-list scans (`BuildItemIndexMap`, `Contains`, `IndexOf`, section rebuilds) with a maintained item-id/index map. For very large documents, use a gap buffer or rope for page order and a separate section-break index; this makes moves and inserts cheap without rebuilding every view.
3. Use a bounded producer/consumer pipeline for decode, encode, and PDF assembly with explicit byte/pixel budgets. The current channels limit some source-image work, but PDF stream inflation and embedded-image preparation still lack global limits.
4. Represent settings and save options as an immutable snapshot passed to services. Avoid reading `AppSettings.Current` from worker threads.
5. Introduce a single serialized operation queue for add, normalize, save, and activation commands, with cancellation and a document version check before applying results.
6. Add focused tests and fuzz/property tests for: pipe framing, URI round trips, EXIF rotations, section filename sanitization, undo/redo, viewer cancellation, malformed PDFs, decompression limits, model-spec validation, and codec output validation.

## Suggested priority order

1. Fix pipe framing/startup queuing, settings initialization, picker exception handling, and save-state snapshotting.
2. Add PDF/image/page/resource limits and close/dispose all cached native resources.
3. Fix filename sanitization, section-rename undo, reverse-single-selection behavior, and URI comma parsing.
4. Isolate native plugins and harden model/spec validation.
5. Add tests and make the native shell-extension build mandatory for each architecture.
