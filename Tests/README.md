# VideoProcessor Integration Tests

Standalone .NET 10 console regression suite. No MAUI workloads, NuGet test frameworks,
third-party .NET libraries, or checked-in media assets are required. The project links
`../Services/VideoProcessor.cs` directly.

## Run

From the repository root:

```powershell
dotnet run --project Tests/VideoProcessor.Tests.csproj -c Release
```

Requires the .NET 10 SDK and FFmpeg plus ffprobe. Both tools are resolved beside the
test executable, in `C:\Program Files\ffmpeg\bin`, then on `PATH`, matching the engine.
FFmpeg must include `libx264`, AAC, lavfi sources, and the standard video/audio filters.
An NVIDIA GPU is not required.

The suite prints individual `PASS` results and exits 0 only when all checks and asset
cleanup succeed. Failures print the exception and return 1. Tool subprocesses have
one-minute deadlines; engine operations share a five-minute cancellation deadline.

## Coverage

- Duration probing and JPEG previews, including a missing frame beyond the video end.
- Concurrent unique original-copy trims and Fit/Fill/Stretch 720p exports.
- Matching-stream fast copy, preservation of input dimensions, and apostrophe concat paths.
- Incompatible-stream normalization, synthesized stereo AAC audio, and output dimensions/FPS.
- Transport-stream cleanup and background music mixing, replacement, and looping.
- The original 0..200 music slider range, including measured output gain at 150% and invalid boundaries.
- Auto GPU selection with CPU fallback and bounded four-clip CPU normalization.
- Fractional progress, cancellation before start and during encoding, and disposal during encoding.
- Unrelated FFmpeg process survival, disposed-engine rejection, and input validation.
- Preview, normalization, partial-output, and test-asset cleanup.

GPU runtime fallback depends on the installed FFmpeg build and hardware. The suite
reports whether a runtime CPU retry occurred; it does not claim to force a GPU failure.
The concurrency assertion verifies the configured limit and completed four-clip output,
not a timing-sensitive measurement of simultaneous encoder processes.

Each run generates two-second clips in a unique system temporary directory containing
spaces and an apostrophe. It redirects the process-local temporary directory variables
so engine scratch files are isolated too, restores them in `finally`, and removes the
entire run directory on success or failure. The unrelated FFmpeg fixture is terminated
only by the test that created it. Other FFmpeg processes are never enumerated or killed.

Keep `Tests/**/*.cs` excluded from the MAUI project's default compile items. This console
project is built separately; no changes to the MAUI project are made here.
