/* Distributed under MIT license. See file LICENSE for detail. */

/* Bounded parallel streaming compression for BrotliEncoderState. */

#ifndef BROTLI_ENC_PARALLEL_H_
#define BROTLI_ENC_PARALLEL_H_

#include <brotli/encode.h>
#include <brotli/types.h>

#if defined(__cplusplus) || defined(c_plusplus)
extern "C" {
#endif

#define BROTLI_PARALLEL_MAX_CHUNKS 4

typedef enum BrotliParallelMode {
  BROTLI_PARALLEL_SERIAL = 0,
  BROTLI_PARALLEL_READY = 1,
  BROTLI_PARALLEL_CONTINUATION = 2
} BrotliParallelMode;

typedef struct BrotliParallelState {
  uint8_t* output;
  uint8_t* history;
  size_t output_stride;
  size_t chunk_sizes[BROTLI_PARALLEL_MAX_CHUNKS];
  size_t chunk_offset;
  int chunk_count;
  int chunk_index;
  BrotliParallelMode mode;
  BROTLI_BOOL holds_lease;
} BrotliParallelState;

BROTLI_INTERNAL void BrotliParallelInit(BrotliParallelState* p);
BROTLI_INTERNAL void BrotliParallelCleanup(BrotliParallelState* p);
BROTLI_INTERNAL BROTLI_BOOL BrotliParallelHasMoreOutput(
    const BrotliParallelState* p);

#if defined(BROTLI_ENABLE_PARALLEL)
/* Call on a new quality-11 continuation with STREAM_OFFSET already set.
   The history must be consecutive bytes immediately preceding this chunk in
   the decoded stream. These bytes are not emitted and require no dictionary. */
BROTLI_INTERNAL BROTLI_BOOL BrotliEncoderPrimeStreamHistory(
    BrotliEncoderState* s, const uint8_t* history, size_t history_size);

BROTLI_INTERNAL BROTLI_BOOL BrotliParallelSetMaxParallelism(
    BrotliEncoderState* s, uint32_t value);

/* Returns 1 if handled (return BROTLI_TRUE), 0 to fall through to serial,
   or -1 on fatal error (return BROTLI_FALSE). */
BROTLI_INTERNAL int BrotliParallelCompressStream(
    BrotliEncoderState* s, BrotliEncoderOperation op, size_t* available_in,
    const uint8_t** next_in, size_t* available_out, uint8_t** next_out,
    size_t* total_out);

BROTLI_INTERNAL const uint8_t* BrotliParallelTakeOutput(
    BrotliEncoderState* s, size_t* size);
#endif  /* BROTLI_ENABLE_PARALLEL */

#if defined(__cplusplus) || defined(c_plusplus)
}  /* extern "C" */
#endif

#endif  /* BROTLI_ENC_PARALLEL_H_ */
