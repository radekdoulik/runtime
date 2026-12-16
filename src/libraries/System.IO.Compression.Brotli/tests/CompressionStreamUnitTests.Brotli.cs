// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.DotNet.RemoteExecutor;
using Xunit;

namespace System.IO.Compression
{
    public partial class BrotliStreamUnitTests : CompressionStreamUnitTestBase
    {
        private const int ParallelStreamMinimum = 8 * 1024 * 1024;
        private const int ParallelStreamFourChunkMinimum = 16 * 1024 * 1024;
        private const int ParallelStreamBatchLength = 32 * 1024 * 1024;

        // These child processes use DOTNET_PROCESSOR_COUNT to force an exact topology.
        public static bool IsParallelCompressionTestSupported => RemoteExecutor.IsSupported &&
            PlatformDetection.IsCoreCLR && PlatformDetection.Is64BitProcess &&
            PlatformDetection.IsMultithreadingSupported && !PlatformDetection.IsWasm;
        public override Stream CreateStream(Stream stream, CompressionMode mode) => new BrotliStream(stream, mode);
        public override Stream CreateStream(Stream stream, CompressionMode mode, bool leaveOpen) => new BrotliStream(stream, mode, leaveOpen);
        public override Stream CreateStream(Stream stream, CompressionLevel level) => new BrotliStream(stream, level);
        public override Stream CreateStream(Stream stream, CompressionLevel level, bool leaveOpen) => new BrotliStream(stream, level, leaveOpen);
        public override Stream CreateStream(Stream stream, ZLibCompressionOptions options, bool leaveOpen) =>
            new BrotliStream(stream, options == null ? null : new BrotliCompressionOptions() { Quality = options.CompressionLevel }, leaveOpen);
        public override Stream BaseStream(Stream stream) => ((BrotliStream)stream).BaseStream;

        protected override bool FlushGuaranteesAllDataWritten => false;

        public static IEnumerable<object[]> UncompressedTestFilesBrotli()
        {
            yield return new object[] { Path.Combine("UncompressedTestFiles", "TestDocument.txt") };
            yield return new object[] { Path.Combine("UncompressedTestFiles", "alice29.txt") };
            yield return new object[] { Path.Combine("UncompressedTestFiles", "asyoulik.txt") };
            yield return new object[] { Path.Combine("UncompressedTestFiles", "cp.html") };
            yield return new object[] { Path.Combine("UncompressedTestFiles", "fields.c") };
            yield return new object[] { Path.Combine("UncompressedTestFiles", "lcet10.txt") };
            yield return new object[] { Path.Combine("UncompressedTestFiles", "plrabn12.txt") };
            yield return new object[] { Path.Combine("UncompressedTestFiles", "sum") };
            yield return new object[] { Path.Combine("UncompressedTestFiles", "xargs.1") };
        }

        // The tests are relying on an implementation detail of BrotliStream, using knowledge of its internal buffer size
        // in various test calculations.  Currently the implementation is using the ArrayPool, which will round up to a
        // power-of-2. If the buffer size employed changes (which could also mean that ArrayPool<byte>.Shared starts giving
        // out different array sizes), the tests will need to be tweaked.
        public override int BufferSize => 1 << 16;

        protected override string CompressedTestFile(string uncompressedPath) => Path.Combine("BrotliTestData", Path.GetFileName(uncompressedPath) + ".br");

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Read_InvalidData_ThrowsInvalidDataException(bool async)
        {
            // The Large Window Brotli escape followed by a zero window size is invalid.
            using MemoryStream input = new(new byte[] { 0x11, 0x00 });
            using BrotliStream decompressor = new(input, CompressionMode.Decompress);
            byte[] buffer = new byte[1];

            if (async)
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => decompressor.ReadAsync(buffer, 0, buffer.Length));
            }
            else
            {
                Assert.Throws<InvalidDataException>(() => decompressor.Read(buffer, 0, buffer.Length));
            }
        }

        [Fact]
        [OuterLoop("Test takes ~6 seconds to run")]
        public override void FlushAsync_DuringWriteAsync() { base.FlushAsync_DuringWriteAsync(); }

        [Fact]
        public void InvalidQuality()
        {
            Assert.Throws<ArgumentOutOfRangeException>("quality", () => new BrotliEncoder(-1, 11));
            Assert.Throws<ArgumentOutOfRangeException>("quality", () => new BrotliEncoder(12, 11));
            Assert.Throws<ArgumentOutOfRangeException>("quality", () => BrotliEncoder.TryCompress(new ReadOnlySpan<byte>(), new Span<byte>(), out int bytesWritten, -1, 13));
            Assert.Throws<ArgumentOutOfRangeException>("quality", () => BrotliEncoder.TryCompress(new ReadOnlySpan<byte>(), new Span<byte>(), out int bytesWritten, 12, 13));
        }

        [Fact]
        public void InvalidWindow()
        {
            Assert.Throws<ArgumentOutOfRangeException>("window", () => new BrotliEncoder(10, -1));
            Assert.Throws<ArgumentOutOfRangeException>("window", () => new BrotliEncoder(10, 9));
            Assert.Throws<ArgumentOutOfRangeException>("window", () => new BrotliEncoder(10, 25));
            Assert.Throws<ArgumentOutOfRangeException>("window", () => BrotliEncoder.TryCompress(new ReadOnlySpan<byte>(), new Span<byte>(), out int bytesWritten, 6, -1));
            Assert.Throws<ArgumentOutOfRangeException>("window", () => BrotliEncoder.TryCompress(new ReadOnlySpan<byte>(), new Span<byte>(), out int bytesWritten, 6, 9));
            Assert.Throws<ArgumentOutOfRangeException>("window", () => BrotliEncoder.TryCompress(new ReadOnlySpan<byte>(), new Span<byte>(), out int bytesWritten, 6, 25));
        }

        [Fact]
        public void GetMaxCompressedSize_Basic()
        {
            Assert.Throws<ArgumentOutOfRangeException>("inputSize", () => BrotliEncoder.GetMaxCompressedLength(-1));
            Assert.Throws<ArgumentOutOfRangeException>("inputSize", () => BrotliEncoder.GetMaxCompressedLength(2_146_959_482));
            Assert.InRange(BrotliEncoder.GetMaxCompressedLength(2_146_959_481), 0, int.MaxValue); // 2_146_959_481 produces int.MaxValue
            Assert.Equal(2, BrotliEncoder.GetMaxCompressedLength(0));
        }

        [Fact]
        public void DestinationBufferWithSizeEqualToMaxCompressedLength_ShouldAlwaysSucceed()
        {
            byte[] source = new byte[256000];
            var rng = new Random(1234);
            rng.NextBytes(source);

            int maxLength = BrotliEncoder.GetMaxCompressedLength(source.Length);
            var resultBuffer = new byte[maxLength];

            Assert.True(BrotliEncoder.TryCompress(source, resultBuffer, out int bytesWritten, quality: 5, window: 10));
            Assert.True(maxLength >= bytesWritten);
        }

        [Fact]
        public void InvalidBrotliCompressionQuality()
        {
            BrotliCompressionOptions options = new();

            Assert.Equal(4, options.Quality); // default value
            Assert.Throws<ArgumentOutOfRangeException>("value", () => options.Quality = -1);
            Assert.Throws<ArgumentOutOfRangeException>("value", () => options.Quality = 12);
        }

        [Fact]
        public void InvalidBrotliCompressionWindowLog2()
        {
            BrotliCompressionOptions options = new();

            Assert.Equal(22, options.WindowLog2); // default value
            Assert.Throws<ArgumentOutOfRangeException>("value", () => options.WindowLog2 = -1);
            Assert.Throws<ArgumentOutOfRangeException>("value", () => options.WindowLog2 = 9);
            Assert.Throws<ArgumentOutOfRangeException>("value", () => options.WindowLog2 = 25);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(int.MinValue)]
        public void InvalidBrotliMaxDegreeOfParallelism(int degree)
        {
            BrotliCompressionOptions options = new();

            Assert.Equal(1, options.MaxDegreeOfParallelism);
            Assert.Throws<ArgumentOutOfRangeException>("value", () => options.MaxDegreeOfParallelism = degree);
        }

        [ConditionalFact(nameof(IsParallelCompressionTestSupported))]
        [OuterLoop("Runs quality-11 compression with several stream options")]
        public void ParallelCompression_OptionsArePerStreamAndSnapshotted()
        {
            RemoteExecutor.Invoke(static () =>
            {
                byte[] source = CreateParallelCompressionInput(ParallelStreamFourChunkMinimum + 123);
                var options = new BrotliCompressionOptions { Quality = 11 };
                using var defaultOutput = new MemoryStream();
                using var twoWorkerOutput = new MemoryStream();
                using var fourWorkerOutput = new MemoryStream();
                using var uncappedWorkerOutput = new MemoryStream();
                using (var defaultStream = new BrotliStream(defaultOutput, options, leaveOpen: true))
                {
                    options.MaxDegreeOfParallelism = 2;
                    defaultStream.Write(source);

                    using var twoWorkerStream = new BrotliStream(twoWorkerOutput, options, leaveOpen: true);
                    options.MaxDegreeOfParallelism = 4;
                    using var fourWorkerStream = new BrotliStream(fourWorkerOutput, options, leaveOpen: true);
                    options.MaxDegreeOfParallelism = int.MaxValue;
                    using var uncappedWorkerStream = new BrotliStream(uncappedWorkerOutput, options, leaveOpen: true);
                    options.MaxDegreeOfParallelism = 1;
                    twoWorkerStream.Write(source);
                    fourWorkerStream.Write(source);
                    uncappedWorkerStream.Write(source);
                }

                byte[] serial = defaultOutput.ToArray();
                using var legacyOutput = new MemoryStream();
                using (var legacyStream = new BrotliStream(legacyOutput, CompressionLevel.SmallestSize, leaveOpen: true))
                {
                    legacyStream.Write(source);
                }

                Assert.Equal<byte>(legacyOutput.ToArray(), serial);
                Assert.Equal<byte>(serial, CompressStream(source, options));

                byte[] parallel = twoWorkerOutput.ToArray();
                Assert.Equal<byte>(parallel, fourWorkerOutput.ToArray());
                Assert.Equal<byte>(parallel, uncappedWorkerOutput.ToArray());
                if (NativeBrotliSupportsParallelCompression())
                {
                    AssertStartsWithFlushedChunk(source.AsSpan(0, source.Length / 4), parallel);
                    Assert.NotEqual<byte>(serial, parallel);
                }
                else
                {
                    Assert.Equal<byte>(serial, parallel);
                }

                AssertRoundTrips(source, parallel);
            }, ParallelCompressionOptions(8)).Dispose();
        }

        [ConditionalTheory(nameof(IsParallelCompressionTestSupported))]
        [OuterLoop("Runs quality-11 compression in child processes")]
        [InlineData(ParallelStreamMinimum - 1, 11, 22, 4, 0)]
        [InlineData(ParallelStreamMinimum, 11, 22, 4, 2)]
        [InlineData(ParallelStreamMinimum + 123, 11, 22, 2, 2)]
        [InlineData(ParallelStreamFourChunkMinimum, 11, 22, 4, 4)]
        [InlineData(ParallelStreamMinimum, 11, 22, 1, 0)]
        [InlineData(ParallelStreamMinimum, 10, 22, 4, 0)]
        [InlineData(ParallelStreamMinimum, 11, 20, 4, 0)]
        public void ParallelCompression_StreamUsesExpectedLayout(int sourceLength, int quality, int windowLog2, int processorCount, int expectedChunkCount)
        {
            RemoteExecutor.Invoke(static (length, q, win, chunks) =>
            {
                int chunkCount = int.Parse(chunks, CultureInfo.InvariantCulture);
                int qualityValue = int.Parse(q, CultureInfo.InvariantCulture);
                int windowValue = int.Parse(win, CultureInfo.InvariantCulture);
                byte[] source = CreateParallelCompressionInput(int.Parse(length, CultureInfo.InvariantCulture));
                var options = new BrotliCompressionOptions
                {
                    Quality = qualityValue,
                    WindowLog2 = windowValue,
                    MaxDegreeOfParallelism = 4
                };
                byte[] compressed = CompressStream(source, options);
                if (chunkCount > 0 && NativeBrotliSupportsParallelCompression())
                {
                    AssertStartsWithFlushedChunk(source.AsSpan(0, source.Length / chunkCount), compressed);
                }
                else
                {
                    options.MaxDegreeOfParallelism = 1;
                    Assert.Equal<byte>(CompressStream(source, options), compressed);
                }

                AssertRoundTrips(source, compressed);
            }, sourceLength.ToString(CultureInfo.InvariantCulture),
                quality.ToString(CultureInfo.InvariantCulture),
                windowLog2.ToString(CultureInfo.InvariantCulture),
                expectedChunkCount.ToString(CultureInfo.InvariantCulture),
                ParallelCompressionOptions(processorCount)).Dispose();
        }

        [ConditionalFact(nameof(IsParallelCompressionTestSupported))]
        [OuterLoop("Encodes successive writes at quality 11")]
        public void ParallelCompression_LeadingFlushStaysSerial()
        {
            RemoteExecutor.Invoke(static () =>
            {
                byte[] source = CreateParallelCompressionInput(ParallelStreamMinimum + 1);
                Assert.Equal<byte>(Compress(1), Compress(4));

                byte[] Compress(int degree)
                {
                    using var output = new MemoryStream();
                    var options = new BrotliCompressionOptions { Quality = 11, MaxDegreeOfParallelism = degree };
                    using (var stream = new BrotliStream(output, options, leaveOpen: true))
                    {
                        stream.Flush();
                        stream.Write(source);
                    }

                    return output.ToArray();
                }
            }, ParallelCompressionOptions(4)).Dispose();
        }

        [ConditionalTheory(nameof(IsParallelCompressionTestSupported))]
        [OuterLoop("Encodes multiple 32 MiB batches at quality 11")]
        [InlineData(false)]
        [InlineData(true)]
        public void ParallelCompression_StreamFinishesMultipleBatches(bool asyncTail)
        {
            RemoteExecutor.Invoke(static async tail =>
            {
                bool hasTail = bool.Parse(tail);
                const int PrefixLength = 2 * ParallelStreamBatchLength;
                byte[] source = CreateParallelCompressionInput(PrefixLength + (hasTail ? 123 : 0));
                for (int i = 0; i < source.Length; i += 8 * 1024 * 1024)
                {
                    source[i] ^= (byte)(1 + i / (8 * 1024 * 1024));
                }

                using var output = new MemoryStream();
                var options = new BrotliCompressionOptions { Quality = 11, MaxDegreeOfParallelism = 4 };
                await using (var stream = new BrotliStream(output, options, leaveOpen: true))
                {
                    // Empty write before parallel data must keep parallel eligibility.
                    stream.Write(ReadOnlySpan<byte>.Empty);

                    if (hasTail)
                    {
                        stream.Write(source.AsSpan(0, ParallelStreamBatchLength));
                        stream.Flush();
                        // Pre-cancellation must not consume input or break continuation state.
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                            stream.WriteAsync(source.AsMemory(ParallelStreamBatchLength), new CancellationToken(canceled: true)).AsTask());
                        stream.Write(source.AsSpan(ParallelStreamBatchLength, ParallelStreamBatchLength));
                        await stream.FlushAsync();
                    }
                    else
                    {
                        // A single >32 MiB write is split into bounded 32 MiB batches.
                        stream.Write(source);
                    }

                    if (NativeBrotliSupportsParallelCompression())
                    {
                        AssertStartsWithFlushedChunk(source.AsSpan(0, ParallelStreamBatchLength / 4), output.GetBuffer().AsSpan(0, (int)output.Length));
                        AssertRoundTrips(source.AsSpan(0, PrefixLength), output.GetBuffer().AsSpan(0, (int)output.Length),
                            expectedStatus: OperationStatus.NeedMoreData);
                    }

                    if (hasTail)
                    {
                        await stream.WriteAsync(source.AsMemory(PrefixLength));
                    }
                }

                AssertRoundTrips(source, output.ToArray());
            }, asyncTail.ToString(), ParallelCompressionOptions(4)).Dispose();
        }

        [ConditionalTheory(nameof(IsParallelCompressionTestSupported))]
        [InlineData(0)] // intra-batch chunk boundary
        [InlineData(1)] // inter-batch split writes (with caller buffer cleared)
        [InlineData(2)] // parallel batch followed by small serial tail
        public void ParallelCompression_NativeCanReferencePrecedingInput(int mode)
        {
            RemoteExecutor.Invoke(static modeString =>
            {
                if (!NativeBrotliSupportsParallelCompression())
                {
                    return;
                }

                int testMode = int.Parse(modeString, CultureInfo.InvariantCulture);
                const int RepeatedLength = 128 * 1024;
                int boundary = testMode == 0 ? ParallelStreamMinimum / 2 : ParallelStreamMinimum;
                int totalLength = testMode == 2 ? boundary + RepeatedLength : boundary * 2;
                byte[] source = new byte[totalLength];
                new Random(42).NextBytes(source.AsSpan(boundary - RepeatedLength, RepeatedLength));
                source.AsSpan(boundary - RepeatedLength, RepeatedLength).CopyTo(source.AsSpan(boundary));

                using var output = new MemoryStream();
                var options = new BrotliCompressionOptions { Quality = 11, MaxDegreeOfParallelism = 2 };
                using (var stream = new BrotliStream(output, options, leaveOpen: true))
                {
                    if (testMode == 0)
                    {
                        stream.Write(source);
                    }
                    else
                    {
                        byte[] firstWrite = source.AsSpan(0, boundary).ToArray();
                        stream.Write(firstWrite);
                        Array.Clear(firstWrite);
                        stream.Write(source.AsSpan(boundary));
                    }
                }

                // A history-free offset continuation would emit the incompressible 128 KiB block twice (~256 KiB).
                byte[] compressed = output.ToArray();
                AssertStartsWithFlushedChunk(source.AsSpan(0, ParallelStreamMinimum / 2), compressed);
                Assert.InRange(compressed.Length, RepeatedLength, RepeatedLength + 16 * 1024);
                AssertRoundTrips(source, compressed);
            }, mode.ToString(CultureInfo.InvariantCulture), ParallelCompressionOptions(4)).Dispose();
        }

        [ConditionalFact(nameof(IsParallelCompressionTestSupported))]
        public void ParallelCompression_NativeBatchLeaseAndCleanup()
        {
            RemoteExecutor.Invoke(static () =>
            {
                if (!NativeBrotliSupportsParallelCompression())
                {
                    return;
                }

                byte[] source = CreateParallelCompressionInput(ParallelStreamMinimum);
                var options = new BrotliCompressionOptions { Quality = 11, MaxDegreeOfParallelism = 4 };
                byte[] serial = CompressStream(source, new BrotliCompressionOptions { Quality = 11 });

                // Hold the process-wide parallel lease while destination writes are blocked mid-drain.
                using (var output = new BlockingFirstWriteStream())
                {
                    using var stream = new BrotliStream(output, options, leaveOpen: true);
                    Task writer = Task.Run(() => stream.Write(source));
                    try
                    {
                        Assert.True(output.WaitForWrite());
                        Assert.Equal<byte>(serial, CompressStream(source, options));
                    }
                    finally
                    {
                        output.ReleaseWrite();
                        Assert.True(writer.Wait(TimeSpan.FromMinutes(3)));
                    }

                    stream.Dispose();
                    byte[] encoded = output.ToArray();
                    AssertStartsWithFlushedChunk(source.AsSpan(0, source.Length / 2), encoded);
                    AssertRoundTrips(source, encoded);
                    Assert.Equal<byte>(encoded, CompressStream(source, options));
                }

                // Destination write failure mid-drain followed by Dispose must release the un-drained batch lease cleanly.
                using (var failingOutput = new ThrowsAfterNWritesStream(writesAllowedBeforeThrow: 0))
                {
                    var failingStream = new BrotliStream(failingOutput, options, leaveOpen: true);
                    Assert.Throws<IOException>(() => failingStream.Write(source));
                    Assert.Throws<IOException>(() => failingStream.Dispose());
                }

                byte[] afterFailure = CompressStream(source, options);
                AssertStartsWithFlushedChunk(source.AsSpan(0, source.Length / 2), afterFailure);
                AssertRoundTrips(source, afterFailure);
            }, ParallelCompressionOptions(4)).Dispose();
        }

        private static RemoteInvokeOptions ParallelCompressionOptions(int processorCount)
        {
            RemoteInvokeOptions options = new();
            options.StartInfo.EnvironmentVariables["DOTNET_PROCESSOR_COUNT"] = processorCount.ToString(CultureInfo.InvariantCulture);
            return options;
        }

        private static byte[] CompressStream(byte[] source, BrotliCompressionOptions options)
        {
            using var output = new MemoryStream();
            using (var stream = new BrotliStream(output, options, leaveOpen: true))
            {
                stream.Write(source);
            }

            return output.ToArray();
        }

        private static bool NativeBrotliSupportsParallelCompression()
        {
            const int MaxParallelism = 0x444E;
            unsafe
            {
                using SafeNativeEncoderHandle state = NativeMethods.BrotliEncoderCreateInstance(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                Assert.False(state.IsInvalid, "Could not create a native Brotli encoder to probe parallel compression.");
                return NativeMethods.BrotliEncoderSetParameter(state, MaxParallelism, 2) != 0;
            }
        }

        private static void AssertStartsWithFlushedChunk(ReadOnlySpan<byte> source, ReadOnlySpan<byte> compressed)
        {
            const int Quality = 1;
            const int Window = 2;
            const int Flush = 1;
            unsafe
            {
                using SafeNativeEncoderHandle state = NativeMethods.BrotliEncoderCreateInstance(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                Assert.False(state.IsInvalid);
                Assert.NotEqual(0, NativeMethods.BrotliEncoderSetParameter(state, Quality, 11));
                Assert.NotEqual(0, NativeMethods.BrotliEncoderSetParameter(state, Window, 22));

                byte[] expected = new byte[BrotliEncoder.GetMaxCompressedLength(source.Length) + 32];
                nuint availableInput = (nuint)source.Length, availableOutput = (nuint)expected.Length;
                fixed (byte* input = source, output = expected)
                {
                    byte* nextInput = input, nextOutput = output;
                    Assert.NotEqual(0, NativeMethods.BrotliEncoderCompressStream(state, Flush, ref availableInput,
                        &nextInput, ref availableOutput, &nextOutput, out nuint totalOutput));
                    Assert.Equal((nuint)0, availableInput);
                    Assert.InRange((int)totalOutput, 1, expected.Length - 1);
                    Assert.Equal(totalOutput, (nuint)expected.Length - availableOutput);
                    Assert.True(compressed.StartsWith(expected.AsSpan(0, (int)totalOutput)),
                        "The stream does not start with the expected flushed chunk.");
                }
            }
        }

        private static byte[] CreateParallelCompressionInput(int length)
        {
            byte[] source = new byte[length];
            Span<byte> span = source;
            ReadOnlySpan<byte> pattern = span.Slice(0, 96 * 1024);
            new Random(42).NextBytes(span.Slice(0, pattern.Length));
            for (int i = pattern.Length; i < span.Length; i += pattern.Length)
            {
                pattern.Slice(0, Math.Min(pattern.Length, span.Length - i)).CopyTo(span.Slice(i));
            }

            return source;
        }

        private static void AssertRoundTrips(ReadOnlySpan<byte> source, ReadOnlySpan<byte> compressed,
            OperationStatus expectedStatus = OperationStatus.Done)
        {
            using BrotliDecoder decoder = default;
            byte[] decoded = new byte[source.Length + 1];
            Assert.Equal(expectedStatus, decoder.Decompress(compressed, decoded, out int consumed, out int written));
            Assert.Equal(compressed.Length, consumed);
            Assert.Equal(source.Length, written);
            Assert.True(source.SequenceEqual(decoded.AsSpan(0, written)));
        }

        private static partial class NativeMethods
        {
            private const string CompressionNative = "System.IO.Compression.Native";

            [LibraryImport(CompressionNative)]
            internal static unsafe partial SafeNativeEncoderHandle BrotliEncoderCreateInstance(IntPtr allocFunc, IntPtr freeFunc, IntPtr opaque);

            [LibraryImport(CompressionNative)]
            internal static unsafe partial int BrotliEncoderSetParameter(SafeNativeEncoderHandle state, int parameter, uint value);

            [LibraryImport(CompressionNative)]
            internal static unsafe partial int BrotliEncoderCompressStream(SafeNativeEncoderHandle state, int operation,
                ref nuint availableIn, byte** nextIn, ref nuint availableOut, byte** nextOut, out nuint totalOut);

            [LibraryImport(CompressionNative)]
            internal static unsafe partial void BrotliEncoderDestroyInstance(IntPtr state);
        }

        private sealed class SafeNativeEncoderHandle : SafeHandle
        {
            public SafeNativeEncoderHandle() : base(IntPtr.Zero, ownsHandle: true) { }

            public override bool IsInvalid => handle == IntPtr.Zero;

            protected override bool ReleaseHandle()
            {
                unsafe
                {
                    NativeMethods.BrotliEncoderDestroyInstance(handle);
                }
                return true;
            }
        }

        private sealed class BlockingFirstWriteStream : MemoryStream
        {
            private readonly ManualResetEventSlim _entered = new();
            private readonly ManualResetEventSlim _release = new();

            internal bool WaitForWrite() => _entered.Wait(TimeSpan.FromMinutes(3));

            internal void ReleaseWrite() => _release.Set();

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                _entered.Set();
                Assert.True(_release.Wait(TimeSpan.FromMinutes(3)));
                base.Write(buffer);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _entered.Dispose();
                    _release.Dispose();
                }

                base.Dispose(disposing);
            }
        }

        private sealed class ThrowsAfterNWritesStream : MemoryStream
        {
            private int _writesRemaining;

            internal ThrowsAfterNWritesStream(int writesAllowedBeforeThrow)
            {
                _writesRemaining = writesAllowedBeforeThrow;
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (_writesRemaining-- <= 0)
                {
                    throw new IOException("Simulated destination write failure.");
                }

                base.Write(buffer);
            }

            public override void Write(byte[] buffer, int offset, int count) =>
                Write(new ReadOnlySpan<byte>(buffer, offset, count));
        }

        [Theory]
        [InlineData(10)]
        [InlineData(15)]
        [InlineData(22)]
        [InlineData(24)]
        public void BrotliCompressionWindowLog2_RoundTrip(int windowLog2)
        {
            byte[] testData = new byte[10000];
            Random.Shared.NextBytes(testData);

            // Compress with specific window size
            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var compressor = new BrotliStream(ms, new BrotliCompressionOptions() { WindowLog2 = windowLog2 }, leaveOpen: true))
                {
                    compressor.Write(testData);
                }
                compressed = ms.ToArray();
            }

            // Decompress and verify
            byte[] decompressed;
            using (var ms = new MemoryStream(compressed))
            using (var decompressor = new BrotliStream(ms, CompressionMode.Decompress))
            using (var resultStream = new MemoryStream())
            {
                decompressor.CopyTo(resultStream);
                decompressed = resultStream.ToArray();
            }

            Assert.Equal(testData.Length, decompressed.Length);
            Assert.Equal<byte>(testData, decompressed);
        }

        [Theory]
        [MemberData(nameof(UncompressedTestFilesBrotli))]
        public async Task BrotliCompressionQuality_SizeInOrder(string testFile)
        {
            using var uncompressedStream = await LocalMemoryStream.ReadAppFileAsync(testFile);

            async Task<long> GetLengthAsync(int compressionQuality)
            {
                uncompressedStream.Position = 0;
                using var mms = new MemoryStream();
                using var compressor = new BrotliStream(mms, new BrotliCompressionOptions() { Quality = compressionQuality });
                await uncompressedStream.CopyToAsync(compressor);
                await compressor.FlushAsync();
                await uncompressedStream.FlushAsync();
                return mms.Length;
            }

            long prev = await GetLengthAsync(0);
            for (int i = 1; i < 12; i++)
            {
                long cur = await GetLengthAsync(i);
                Assert.True(cur <= prev, $"Expected {cur} <= {prev} for quality {i}");
                prev = cur;
            }
        }

        [Fact]
        public void GetMaxCompressedSize()
        {
            string uncompressedFile = UncompressedTestFile();
            string compressedFile = CompressedTestFile(uncompressedFile);
            int maxCompressedSize = BrotliEncoder.GetMaxCompressedLength((int)new FileInfo(uncompressedFile).Length);
            int actualCompressedSize = (int)new FileInfo(compressedFile).Length;
            Assert.True(maxCompressedSize >= actualCompressedSize, $"MaxCompressedSize: {maxCompressedSize}, ActualCompressedSize: {actualCompressedSize}");
        }

        /// <summary>
        /// Test to ensure that when given an empty Destination span, the decoder will consume no input and write no output.
        /// </summary>
        [Fact]
        public void Decompress_WithEmptyDestination()
        {
            string testFile = UncompressedTestFile();
            byte[] sourceBytes = File.ReadAllBytes(CompressedTestFile(testFile));
            byte[] destinationBytes = new byte[0];
            ReadOnlySpan<byte> source = new ReadOnlySpan<byte>(sourceBytes);
            Span<byte> destination = new Span<byte>(destinationBytes);

            Assert.False(BrotliDecoder.TryDecompress(source, destination, out int bytesWritten), "TryDecompress completed successfully but should have failed due to too short of a destination array");
            Assert.Equal(0, bytesWritten);

            BrotliDecoder decoder = default;
            var result = decoder.Decompress(source, destination, out int bytesConsumed, out bytesWritten);
            Assert.Equal(0, bytesWritten);
            Assert.Equal(0, bytesConsumed);
            Assert.Equal(OperationStatus.DestinationTooSmall, result);
        }

        /// <summary>
        /// Test to ensure that when given an empty source span, the decoder will consume no input and write no output
        /// </summary>
        [Fact]
        public void Decompress_WithEmptySource()
        {
            byte[] sourceBytes = new byte[0];
            byte[] destinationBytes = new byte[100000];
            ReadOnlySpan<byte> source = new ReadOnlySpan<byte>(sourceBytes);
            Span<byte> destination = new Span<byte>(destinationBytes);

            Assert.False(BrotliDecoder.TryDecompress(source, destination, out int bytesWritten), "TryDecompress completed successfully but should have failed due to too short of a source array");
            Assert.Equal(0, bytesWritten);

            BrotliDecoder decoder = default;
            var result = decoder.Decompress(source, destination, out int bytesConsumed, out bytesWritten);
            Assert.Equal(0, bytesWritten);
            Assert.Equal(0, bytesConsumed);
            Assert.Equal(OperationStatus.NeedMoreData, result);
        }

        /// <summary>
        /// Test to ensure that when given an empty Destination span, the encoder consume no input and write no output
        /// </summary>
        [Fact]
        public void Compress_WithEmptyDestination()
        {
            string testFile = UncompressedTestFile();
            byte[] correctUncompressedBytes = File.ReadAllBytes(testFile);
            byte[] empty = new byte[0];
            ReadOnlySpan<byte> source = new ReadOnlySpan<byte>(correctUncompressedBytes);
            Span<byte> destination = new Span<byte>(empty);

            Assert.False(BrotliEncoder.TryCompress(source, destination, out int bytesWritten), "TryCompress completed successfully but should have failed due to too short of a destination array");
            Assert.Equal(0, bytesWritten);

            BrotliEncoder encoder = default;
            var result = encoder.Compress(source, destination, out int bytesConsumed, out bytesWritten, false);
            Assert.Equal(0, bytesWritten);
            Assert.Equal(0, bytesConsumed);
            Assert.Equal(OperationStatus.DestinationTooSmall, result);

            result = encoder.Compress(source, destination, out bytesConsumed, out bytesWritten, isFinalBlock: true);
            Assert.Equal(0, bytesWritten);
            Assert.Equal(0, bytesConsumed);
            Assert.Equal(OperationStatus.DestinationTooSmall, result);
        }

        /// <summary>
        /// Test to ensure that when given an empty source span, the decoder will consume no input and write no output (until the finishing block)
        /// </summary>
        [Fact]
        public void Compress_WithEmptySource()
        {
            byte[] sourceBytes = new byte[0];
            byte[] destinationBytes = new byte[100000];
            ReadOnlySpan<byte> source = new ReadOnlySpan<byte>(sourceBytes);
            Span<byte> destination = new Span<byte>(destinationBytes);

            Assert.True(BrotliEncoder.TryCompress(source, destination, out int bytesWritten));
            // The only byte written should be the Brotli end of stream byte which varies based on the window/quality
            Assert.Equal(1, bytesWritten);

            BrotliEncoder encoder = default;
            var result = encoder.Compress(source, destination, out int bytesConsumed, out bytesWritten, false);
            Assert.Equal(0, bytesWritten);
            Assert.Equal(0, bytesConsumed);
            Assert.Equal(OperationStatus.Done, result);

            result = encoder.Compress(source, destination, out bytesConsumed, out bytesWritten, isFinalBlock: true);
            Assert.Equal(1, bytesWritten);
            Assert.Equal(0, bytesConsumed);
            Assert.Equal(OperationStatus.Done, result);
        }

        /// <summary>
        /// Test that the decoder can handle partial chunks of flushed encoded data sent from the BrotliEncoder
        /// </summary>
        [Fact]
        public void RoundTrip_Chunks()
        {
            int chunkSize = 100;
            int totalSize = 20000;
            BrotliEncoder encoder = default;
            BrotliDecoder decoder = default;
            for (int i = 0; i < totalSize; i += chunkSize)
            {
                byte[] uncompressed = new byte[chunkSize];
                Random.Shared.NextBytes(uncompressed);
                byte[] compressed = new byte[BrotliEncoder.GetMaxCompressedLength(chunkSize)];
                byte[] decompressed = new byte[chunkSize];
                var uncompressedSpan = new ReadOnlySpan<byte>(uncompressed);
                var compressedSpan = new Span<byte>(compressed);
                var decompressedSpan = new Span<byte>(decompressed);

                int totalWrittenThisIteration = 0;
                var compress = encoder.Compress(uncompressedSpan, compressedSpan, out int bytesConsumed, out int bytesWritten, isFinalBlock: false);
                totalWrittenThisIteration += bytesWritten;
                compress = encoder.Flush(compressedSpan.Slice(bytesWritten), out bytesWritten);
                totalWrittenThisIteration += bytesWritten;

                var res = decoder.Decompress(compressedSpan.Slice(0, totalWrittenThisIteration), decompressedSpan, out int decompressbytesConsumed, out int decompressbytesWritten);
                Assert.Equal(totalWrittenThisIteration, decompressbytesConsumed);
                Assert.Equal(bytesConsumed, decompressbytesWritten);
                Assert.Equal<byte>(uncompressed, decompressedSpan.ToArray());
            }
        }

        [Theory]
        [OuterLoop("Full set of UncompressedTestFiles takes around 15s to run")]
        [MemberData(nameof(UncompressedTestFiles))]
        public void ReadFully(string testFile)
        {
            byte[] correctUncompressedBytes = File.ReadAllBytes(testFile);
            byte[] compressedBytes = File.ReadAllBytes(CompressedTestFile(testFile));
            byte[] actualUncompressedBytes = new byte[correctUncompressedBytes.Length + 10000];
            ReadOnlySpan<byte> source = new ReadOnlySpan<byte>(compressedBytes);
            Span<byte> destination = new Span<byte>(actualUncompressedBytes);
            Assert.True(BrotliDecoder.TryDecompress(source, destination, out int bytesWritten), "TryDecompress did not complete successfully");
            Assert.Equal(correctUncompressedBytes.Length, bytesWritten);
            Assert.Equal<byte>(correctUncompressedBytes, actualUncompressedBytes.AsSpan(0, correctUncompressedBytes.Length).ToArray());
        }

        [Theory]
        [OuterLoop("Full set of UncompressedTestFiles takes around 15s to run")]
        [MemberData(nameof(UncompressedTestFiles))]
        public void ReadWithState(string testFile)
        {
            byte[] correctUncompressedBytes = File.ReadAllBytes(testFile);
            byte[] compressedBytes = File.ReadAllBytes(CompressedTestFile(testFile));
            byte[] actualUncompressedBytes = new byte[correctUncompressedBytes.Length];
            Decompress_WithState(compressedBytes, actualUncompressedBytes);

            Assert.Equal<byte>(correctUncompressedBytes, actualUncompressedBytes);
        }

        [Theory]
        [OuterLoop("Full set of UncompressedTestFiles takes around 15s to run")]
        [MemberData(nameof(UncompressedTestFiles))]
        public void ReadWithoutState(string testFile)
        {
            byte[] correctUncompressedBytes = File.ReadAllBytes(testFile);
            byte[] compressedBytes = File.ReadAllBytes(CompressedTestFile(testFile));
            byte[] actualUncompressedBytes = new byte[correctUncompressedBytes.Length];
            Decompress_WithoutState(compressedBytes, actualUncompressedBytes);

            Assert.Equal<byte>(correctUncompressedBytes, actualUncompressedBytes);
        }

        [Theory]
        [OuterLoop("Full set of UncompressedTestFiles takes around 15s to run")]
        [MemberData(nameof(UncompressedTestFiles))]
        public void WriteFully(string testFile)
        {
            byte[] correctUncompressedBytes = File.ReadAllBytes(testFile);
            byte[] compressedBytes = new byte[BrotliEncoder.GetMaxCompressedLength(correctUncompressedBytes.Length)];
            byte[] actualUncompressedBytes = new byte[BrotliEncoder.GetMaxCompressedLength(correctUncompressedBytes.Length)];

            Span<byte> destination = new Span<byte>(compressedBytes);

            Assert.True(BrotliEncoder.TryCompress(correctUncompressedBytes, destination, out int bytesWritten));
            Assert.True(BrotliDecoder.TryDecompress(destination, actualUncompressedBytes, out bytesWritten));
            Assert.Equal(correctUncompressedBytes.Length, bytesWritten);

            Assert.Equal<byte>(correctUncompressedBytes, actualUncompressedBytes.AsSpan(0, correctUncompressedBytes.Length).ToArray());
        }

        [Theory]
        [OuterLoop("Full set of UncompressedTestFiles takes around 15s to run")]
        [MemberData(nameof(UncompressedTestFiles))]
        public void WriteWithState(string testFile)
        {
            byte[] correctUncompressedBytes = File.ReadAllBytes(testFile);
            byte[] compressedBytes = new byte[BrotliEncoder.GetMaxCompressedLength(correctUncompressedBytes.Length)];
            byte[] actualUncompressedBytes = new byte[correctUncompressedBytes.Length];

            Compress_WithState(correctUncompressedBytes, compressedBytes);
            Decompress_WithState(compressedBytes, actualUncompressedBytes);

            Assert.Equal<byte>(correctUncompressedBytes, actualUncompressedBytes);
        }

        [Theory]
        [OuterLoop("Full set of UncompressedTestFiles takes around 15s to run")]
        [MemberData(nameof(UncompressedTestFiles))]
        public void WriteWithoutState(string testFile)
        {
            byte[] correctUncompressedBytes = File.ReadAllBytes(testFile);
            byte[] compressedBytes = new byte[BrotliEncoder.GetMaxCompressedLength(correctUncompressedBytes.Length)];
            byte[] actualUncompressedBytes = new byte[correctUncompressedBytes.Length];

            Compress_WithoutState(correctUncompressedBytes, compressedBytes);
            Decompress_WithoutState(compressedBytes, actualUncompressedBytes);

            Assert.Equal<byte>(correctUncompressedBytes, actualUncompressedBytes);
        }

        [Theory]
        [OuterLoop("Full set of UncompressedTestFiles takes around 15s to run")]
        [MemberData(nameof(UncompressedTestFiles))]
        public void WriteStream(string testFile)
        {
            byte[] correctUncompressedBytes = File.ReadAllBytes(testFile);
            byte[] compressedBytes = Compress_Stream(correctUncompressedBytes, CompressionLevel.Optimal).ToArray();
            byte[] actualUncompressedBytes = Decompress_Stream(compressedBytes).ToArray();

            Assert.Equal<byte>(correctUncompressedBytes, actualUncompressedBytes);
        }

        [Theory]
        [InlineData(1000, CompressionLevel.Fastest)]
        [InlineData(1000, CompressionLevel.Optimal)]
        [InlineData(1000, CompressionLevel.NoCompression)]
        public static void Roundtrip_WriteByte_ReadByte_Success(int totalLength, CompressionLevel level)
        {
            byte[] correctUncompressedBytes = Enumerable.Range(0, totalLength).Select(i => (byte)i).ToArray();

            byte[] compressedBytes;
            using (var ms = new MemoryStream())
            {
                var bs = new BrotliStream(ms, level);
                foreach (byte b in correctUncompressedBytes)
                {
                    bs.WriteByte(b);
                }
                bs.Dispose();
                compressedBytes = ms.ToArray();
            }

            byte[] decompressedBytes = new byte[correctUncompressedBytes.Length];
            using (var ms = new MemoryStream(compressedBytes))
            using (var bs = new BrotliStream(ms, CompressionMode.Decompress))
            {
                for (int i = 0; i < decompressedBytes.Length; i++)
                {
                    int b = bs.ReadByte();
                    Assert.InRange(b, 0, 255);
                    decompressedBytes[i] = (byte)b;
                }
                Assert.Equal(-1, bs.ReadByte());
                Assert.Equal(-1, bs.ReadByte());
            }

            Assert.Equal<byte>(correctUncompressedBytes, decompressedBytes);
        }

        private static void Compress_WithState(ReadOnlySpan<byte> input, Span<byte> output)
        {
            BrotliEncoder encoder = default;
            while (!input.IsEmpty && !output.IsEmpty)
            {
                encoder.Compress(input, output, out int bytesConsumed, out int written, isFinalBlock: false);
                input = input.Slice(bytesConsumed);
                output = output.Slice(written);
            }
            encoder.Compress(ReadOnlySpan<byte>.Empty, output, out int bytesConsumed2, out int bytesWritten, isFinalBlock: true);
        }

        private static void Decompress_WithState(ReadOnlySpan<byte> input, Span<byte> output)
        {
            BrotliDecoder decoder = default;
            while (!input.IsEmpty && !output.IsEmpty)
            {
                decoder.Decompress(input, output, out int bytesConsumed, out int written);
                input = input.Slice(bytesConsumed);
                output = output.Slice(written);
            }
        }

        private static void Compress_WithoutState(ReadOnlySpan<byte> input, Span<byte> output)
        {
            BrotliEncoder.TryCompress(input, output, out int bytesWritten);
        }

        private static void Decompress_WithoutState(ReadOnlySpan<byte> input, Span<byte> output)
        {
            BrotliDecoder.TryDecompress(input, output, out int bytesWritten);
        }

        [Fact]
        public void InvalidBrotliDecompressionMaxWindowLog2()
        {
            BrotliDecompressionOptions options = new();

            Assert.Equal(24, options.MaxWindowLog2); // default value
            Assert.Throws<ArgumentOutOfRangeException>("value", () => options.MaxWindowLog2 = -1);
            Assert.Throws<ArgumentOutOfRangeException>("value", () => options.MaxWindowLog2 = 9);
            Assert.Throws<ArgumentOutOfRangeException>("value", () => options.MaxWindowLog2 = 31);
        }

        [Fact]
        public void BrotliDecompressionOptions_NullArgument_Throws()
        {
            Assert.Throws<ArgumentNullException>("decompressionOptions", () => new BrotliDecoder(null));
            Assert.Throws<ArgumentNullException>("decompressionOptions", () => new BrotliStream(new MemoryStream(), (BrotliDecompressionOptions)null));
            Assert.Throws<ArgumentNullException>("stream", () => new BrotliStream(null, new BrotliDecompressionOptions()));
        }

        [Theory]
        [InlineData(10)]
        [InlineData(16)]
        [InlineData(17)]
        [InlineData(22)]
        [InlineData(24)]
        public void BrotliDecompressionOptions_StandardWindow_RoundTrips(int windowLog2)
        {
            byte[] testData = CreateWindowTestData();
            byte[] compressed = CompressWithWindowLog2(testData, windowLog2);

            Assert.Equal<byte>(testData, DecompressWithOptions(compressed, new BrotliDecompressionOptions { MaxWindowLog2 = windowLog2 }));
        }

        [Theory]
        [InlineData(25)]
        [InlineData(30)]
        public void BrotliLargeWindow_RequiresOptIn(int windowLog2)
        {
            byte[] testData = s_largeWindowPayload;
            byte[] compressed = CreateLargeWindowCompressed(windowLog2);

            // Large Window Brotli is not part of RFC 7932, so a decoder that did not opt in rejects the stream.
            Assert.Throws<InvalidDataException>(() => DecompressWithOptions(compressed, decompressionOptions: null));

            Assert.Equal<byte>(testData, DecompressWithOptions(compressed, new BrotliDecompressionOptions { MaxWindowLog2 = windowLog2 }));

            // A window larger than the configured maximum is reported the same way as any other invalid stream.
            Assert.Throws<InvalidDataException>(() => DecompressWithOptions(compressed, new BrotliDecompressionOptions { MaxWindowLog2 = windowLog2 - 1 }));
        }

        [Fact]
        public void BrotliDecompressionOptions_RejectsWindowLargerThanMaxWindowLog2()
        {
            byte[] testData = CreateWindowTestData();
            byte[] compressed = CompressWithWindowLog2(testData, 22);

            // A window larger than the configured maximum is reported the same way as any other invalid stream.
            Assert.Throws<InvalidDataException>(() => DecompressWithOptions(compressed, new BrotliDecompressionOptions { MaxWindowLog2 = 10 }));

            Assert.Equal<byte>(testData, DecompressWithOptions(compressed, new BrotliDecompressionOptions { MaxWindowLog2 = 22 }));
        }

        [Fact]
        public void BrotliDecoder_LargeWindow_RoundTrips()
        {
            byte[] testData = s_largeWindowPayload;
            byte[] compressed = CreateLargeWindowCompressed(30);
            byte[] decompressed = new byte[testData.Length];

            using (BrotliDecoder decoder = new(new BrotliDecompressionOptions { MaxWindowLog2 = 30 }))
            {
                Assert.Equal(OperationStatus.Done, decoder.Decompress(compressed, decompressed, out int bytesConsumed, out int bytesWritten));
                Assert.Equal(compressed.Length, bytesConsumed);
                Assert.Equal(testData.Length, bytesWritten);
            }

            Assert.Equal<byte>(testData, decompressed);

            BrotliDecompressionOptions limitedOptions = new() { MaxWindowLog2 = 29 };
            using BrotliDecoder limitedDecoder = new(limitedOptions);
            Assert.Equal(OperationStatus.InvalidData, limitedDecoder.Decompress(compressed, new byte[testData.Length], out int limitedBytesConsumed, out int limitedBytesWritten));
            Assert.Equal(0, limitedBytesConsumed);
            Assert.Equal(0, limitedBytesWritten);
        }

        [Fact]
        public void BrotliDecoder_LargeWindowHeaderSplitAcrossCalls_ReportsNeedMoreData()
        {
            byte[] testData = s_largeWindowPayload;
            byte[] compressed = CreateLargeWindowCompressed(30);

            using BrotliDecoder decoder = new(new BrotliDecompressionOptions { MaxWindowLog2 = 30 });

            // The Large Window Brotli header spans two bytes, so one byte is not enough to determine the window size.
            Assert.Equal(OperationStatus.NeedMoreData, decoder.Decompress(compressed.AsSpan(0, 1), new byte[64], out int bytesConsumed, out int bytesWritten));
            Assert.Equal(0, bytesConsumed);
            Assert.Equal(0, bytesWritten);

            // Resubmitting the unconsumed header alongside the rest of the stream, through a small nonempty destination
            // that forces repeated DestinationTooSmall calls, must still complete and retain the validated window.
            byte[] decompressed = new byte[testData.Length];
            int totalConsumed = 0, totalWritten = 0;
            ReadOnlySpan<byte> remaining = compressed;
            OperationStatus status;

            do
            {
                int chunkSize = Math.Min(4, decompressed.Length - totalWritten);
                status = decoder.Decompress(remaining, decompressed.AsSpan(totalWritten, chunkSize), out bytesConsumed, out bytesWritten);
                remaining = remaining.Slice(bytesConsumed);
                totalConsumed += bytesConsumed;
                totalWritten += bytesWritten;
            } while (status == OperationStatus.DestinationTooSmall);

            Assert.Equal(OperationStatus.Done, status);
            Assert.Equal(compressed.Length, totalConsumed);
            Assert.Equal(testData.Length, totalWritten);
            Assert.Equal<byte>(testData, decompressed);
        }

        [Fact]
        public void BrotliDecoder_EmptyDestination_DoesNotBypassWindowValidation()
        {
            byte[] testData = s_largeWindowPayload;
            byte[] largeWindowCompressed = CreateLargeWindowCompressed(30);

            using BrotliDecoder decoder = new(new BrotliDecompressionOptions { MaxWindowLog2 = 25 });

            // An empty destination makes no decompression progress, so the source below is never actually consumed.
            byte[] unconsumedSource = { 0x00 };
            Assert.Equal(OperationStatus.DestinationTooSmall, decoder.Decompress(unconsumedSource, Array.Empty<byte>(), out int bytesConsumed, out int bytesWritten));
            Assert.Equal(0, bytesConsumed);
            Assert.Equal(0, bytesWritten);

            // Swapping in a stream whose window (30) exceeds the configured maximum (25) must still be rejected, even
            // though the previous call saw a header that would have been within range.
            Assert.Equal(OperationStatus.InvalidData, decoder.Decompress(largeWindowCompressed, new byte[testData.Length], out bytesConsumed, out bytesWritten));
            Assert.Equal(0, bytesConsumed);
            Assert.Equal(0, bytesWritten);
        }

        [Fact]
        public void BrotliStream_SingleByteLargeWindowEscape_ThrowsForBothConstructors()
        {
            // 0x11 starts the "Large Window Brotli" escape sequence. Without opting in, the native decoder rejects it
            // immediately rather than waiting for the second header byte.
            byte[] truncatedLargeWindowEscape = { 0x11 };

            Assert.Throws<InvalidDataException>(() => Decompress_Stream(truncatedLargeWindowEscape));
            Assert.Throws<InvalidDataException>(() => DecompressWithOptions(truncatedLargeWindowEscape, new BrotliDecompressionOptions()));
        }

        private static byte[] CreateWindowTestData()
        {
            // Deliberately smaller than the encoder input block size, so that declaring a large window does not make either
            // side allocate a buffer proportional to that window.
            return CreatePattern(8 * 1024);
        }

        private static byte[] CompressWithWindowLog2(byte[] input, int windowLog2)
        {
            using MemoryStream output = new();
            using (BrotliStream compressor = new(output, new BrotliCompressionOptions { WindowLog2 = windowLog2 }, leaveOpen: true))
            {
                compressor.Write(input);
            }

            return output.ToArray();
        }

        // BrotliEncoder only ever produces streams up to the standard 24-bit window (RFC 7932); it has no "Large Window
        // Brotli" support, and this test suite intentionally keeps it that way (see PR discussion on #135846). This
        // fixture was generated once, offline, by driving the native encoder directly (BrotliEncoderCompressStream with
        // BROTLI_PARAM_LARGE_WINDOW=1) to produce a genuine "Large Window Brotli" stream for s_largeWindowPayload.
        // Only byte[1] (the declared window value, 10-30, encoded in the low 6 bits) varies between window sizes; the
        // metablock payload for this tiny input is identical regardless of the configured window.
        private static readonly byte[] s_largeWindowPayload = CreatePattern(64);

        private static readonly byte[] s_largeWindowFixtureTemplate =
        {
            0x11, 0x1E, 0x7E, 0x00, 0x02, 0x00, 0x1F, 0x3E, 0x5D, 0x7C, 0x9B, 0xBA, 0xD9, 0xF8, 0x17, 0x36,
            0x55, 0x74, 0x93, 0xB2, 0xD1, 0xF0, 0x0F, 0x2E, 0x4D, 0x6C, 0x8B, 0xAA, 0xC9, 0xE8, 0x07, 0x26,
            0x45, 0x64, 0x83, 0xA2, 0xC1, 0xE0, 0xFF, 0x1E, 0x3D, 0x5C, 0x7B, 0x9A, 0xB9, 0xD8, 0xF7, 0x16,
            0x35, 0x54, 0x73, 0x92, 0xB1, 0xD0, 0xEF, 0x0E, 0x2D, 0x4C, 0x6B, 0x8A, 0xA9, 0xC8, 0xE7, 0x06,
            0x25, 0x44, 0x63, 0x82, 0xA1, 0x03
        };

        private static byte[] CreatePattern(int length)
        {
            byte[] data = new byte[length];
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = (byte)(i * 31);
            }

            return data;
        }

        private static byte[] CreateLargeWindowCompressed(int windowLog2)
        {
            byte[] compressed = (byte[])s_largeWindowFixtureTemplate.Clone();
            compressed[1] = (byte)windowLog2;
            return compressed;
        }

        private static byte[] DecompressWithOptions(byte[] compressed, BrotliDecompressionOptions decompressionOptions)
        {
            using MemoryStream input = new(compressed);
            using BrotliStream decompressor = decompressionOptions is null
                ? new BrotliStream(input, CompressionMode.Decompress)
                : new BrotliStream(input, decompressionOptions);
            using MemoryStream output = new();

            decompressor.CopyTo(output);
            return output.ToArray();
        }

        private static MemoryStream Compress_Stream(ReadOnlySpan<byte> input, CompressionLevel compressionLevel)
        {
            using (var inputStream = new MemoryStream(input.ToArray()))
            {
                var outputStream = new MemoryStream();
                var compressor = new BrotliStream(outputStream, compressionLevel, true);
                inputStream.CopyTo(compressor);
                compressor.Dispose();
                return outputStream;
            }
        }

        private static MemoryStream Decompress_Stream(ReadOnlySpan<byte> input)
        {
            using (var inputStream = new MemoryStream(input.ToArray()))
            {
                var outputStream = new MemoryStream();
                var decompressor = new BrotliStream(inputStream, CompressionMode.Decompress, true);
                decompressor.CopyTo(outputStream);
                decompressor.Dispose();
                return outputStream;
            }
        }
    }
}
