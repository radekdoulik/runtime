# System.IO.Compression.Brotli
Contains the source and tests of assembly System.IO.Compression.Brotli, which includes types used to compress and decompress stream and streamless data using the Brotli algorithm.

## Contribution Bar
- [x] [We consider new features, new APIs and performance changes](../../libraries/README.md#primary-bar)
- [x] [We consider PRs that target this library for new source code analyzers](../../libraries/README.md#secondary-bars)

See the [Help Wanted](https://github.com/dotnet/runtime/issues?q=is%3Aopen+is%3Aissue+label%3Aarea-System.IO.Compression+label%3A%22help+wanted%22) issues. We don't have a specific label for Brotli issues so you will need to read through the list and see if something is available.

## Deployment
`System.IO.Compression.Brotli` is included in the shared framework since .NET Core 2.1 and .NET standard 2.1.

## Parallel Compression
Set `BrotliCompressionOptions.MaxDegreeOfParallelism` above its default of `1` and pass the options to `BrotliStream` to enable bounded parallel compression for that stream.

The bundled native Brotli encoder enables parallel batching on 64-bit platforms with at least two processors when quality is 11 and window is 22, starting on a first nonempty write of at least 8 MiB with no preceding flush. It uses bounded batches of at most 32 MiB and up to four workers for one active parallel batch at a time per process, with no total input cap. Parallel chunks prime from up to 4 MiB - 16 B of preceding stream history so decoding requires no external dictionary. System Brotli builds, browser, and WASI run serially.

## See also
 - [`System.IO.Compression`](../System.IO.Compression#readme)
