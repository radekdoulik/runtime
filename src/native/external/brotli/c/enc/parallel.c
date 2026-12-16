/* Distributed under MIT license. See file LICENSE for detail. */

/* Bounded parallel streaming compression for quality-11, window-22 streams. */

#include "parallel.h"

#include <stdlib.h>  /* abort, free, malloc */
#include <string.h>  /* memcpy, memset */

#include "dictionary_hash.h"
#include "state.h"

#if defined(BROTLI_ENABLE_PARALLEL)

#if defined(_WIN32)
#if !defined(WIN32_LEAN_AND_MEAN)
#define WIN32_LEAN_AND_MEAN
#endif
#include <process.h>
#include <windows.h>
typedef HANDLE BrotliWorkerHandle;
#else
#include <pthread.h>
#include <unistd.h>
typedef pthread_t BrotliWorkerHandle;
#endif

#if defined(__cplusplus) || defined(c_plusplus)
extern "C" {
#endif

#define BROTLI_PARALLEL_MIN_BATCH ((size_t)8 * 1024 * 1024)
#define BROTLI_PARALLEL_FOUR_CHUNK_THRESHOLD ((size_t)16 * 1024 * 1024)
#define BROTLI_PARALLEL_MAX_BATCH ((size_t)32 * 1024 * 1024)
#define BROTLI_PARALLEL_WINDOW_SIZE ((size_t)1 << BROTLI_DEFAULT_WINDOW)
#define BROTLI_PARALLEL_HISTORY_LENGTH (BROTLI_PARALLEL_WINDOW_SIZE - 16)
#define BROTLI_PARALLEL_MAX_WORKERS BROTLI_PARALLEL_MAX_CHUNKS
#define BROTLI_PARALLEL_CHUNK_OVERHEAD ((size_t)32)

typedef struct BrotliParallelBatch {
  const uint8_t* source;
  const uint8_t* history;
  uint8_t* output;
  size_t* chunk_sizes;
  size_t source_len;
  size_t history_len;
  size_t output_stride;
  int chunk_count;
  int worker_count;
  BROTLI_BOOL has_predecessor;
} BrotliParallelBatch;

typedef struct BrotliParallelWorker {
  const BrotliParallelBatch* batch;
  int lane;
} BrotliParallelWorker;

#if defined(_WIN32)
static volatile LONG g_brotli_parallel_in_use = 0;

static BROTLI_BOOL TryAcquireParallelLease(void) {
  return TO_BROTLI_BOOL(
      InterlockedCompareExchange(&g_brotli_parallel_in_use, 1, 0) == 0);
}

static void ReleaseParallelLease(void) {
  InterlockedExchange(&g_brotli_parallel_in_use, 0);
}

static uint32_t GetOsProcessorCount(void) {
  DWORD count = GetActiveProcessorCount(ALL_PROCESSOR_GROUPS);
  return count > 0 ? (uint32_t)count : 1u;
}
#else
static volatile int g_brotli_parallel_in_use = 0;

static BROTLI_BOOL TryAcquireParallelLease(void) {
#if defined(__ATOMIC_ACQ_REL)
  int expected = 0;
  return TO_BROTLI_BOOL(__atomic_compare_exchange_n(
      &g_brotli_parallel_in_use, &expected, 1, 0,
      __ATOMIC_ACQ_REL, __ATOMIC_RELAXED));
#else
  return TO_BROTLI_BOOL(
      __sync_bool_compare_and_swap(&g_brotli_parallel_in_use, 0, 1));
#endif
}

static void ReleaseParallelLease(void) {
#if defined(__ATOMIC_RELEASE)
  __atomic_store_n(&g_brotli_parallel_in_use, 0, __ATOMIC_RELEASE);
#else
  __sync_lock_release(&g_brotli_parallel_in_use);
#endif
}

static uint32_t GetOsProcessorCount(void) {
  long count = sysconf(_SC_NPROCESSORS_ONLN);
  return count > 0 ? (uint32_t)count : 1u;
}
#endif

static size_t CompressChunk(const BrotliParallelBatch* batch, int index) {
  size_t start = ((size_t)index * batch->source_len) / (size_t)batch->chunk_count;
  size_t end =
      ((size_t)(index + 1) * batch->source_len) / (size_t)batch->chunk_count;
  uint32_t offset = batch->has_predecessor
      ? (uint32_t)BROTLI_PARALLEL_WINDOW_SIZE
      : (uint32_t)start;
  size_t history_len =
      (index == 0) ? batch->history_len : BROTLI_PARALLEL_HISTORY_LENGTH;
  const uint8_t* history = (index == 0)
      ? batch->history
      : (batch->source + start - history_len);
  BrotliEncoderState* state = BrotliEncoderCreateInstance(NULL, NULL, NULL);
  size_t input_remaining = end - start;
  size_t output_remaining = batch->output_stride;
  const uint8_t* input = batch->source + start;
  uint8_t* output = batch->output + (size_t)index * batch->output_stride;
  size_t result = 0;

  if (state == NULL) return 0;

  if (BrotliEncoderSetParameter(
          state, BROTLI_PARAM_QUALITY, BROTLI_MAX_QUALITY) &&
      BrotliEncoderSetParameter(
          state, BROTLI_PARAM_LGWIN, BROTLI_DEFAULT_WINDOW) &&
      BrotliEncoderSetParameter(
          state, BROTLI_PARAM_STREAM_OFFSET, offset) &&
      (history_len == 0 ||
       BrotliEncoderPrimeStreamHistory(state, history, history_len)) &&
      BrotliEncoderCompressStream(state, BROTLI_OPERATION_FLUSH,
          &input_remaining, &input, &output_remaining, &output, NULL) &&
      input_remaining == 0 && !BrotliEncoderHasMoreOutput(state)) {
    result = batch->output_stride - output_remaining;
  }

  BrotliEncoderDestroyInstance(state);
  return result;
}

static void CompressLane(const BrotliParallelBatch* batch, int lane) {
  int i;
  for (i = lane; i < batch->chunk_count; i += batch->worker_count) {
    batch->chunk_sizes[i] = CompressChunk(batch, i);
  }
}

#if defined(_WIN32)
static unsigned __stdcall RunWorker(void* argument) {
  const BrotliParallelWorker* worker = (const BrotliParallelWorker*)argument;
  CompressLane(worker->batch, worker->lane);
  return 0;
}

static BROTLI_BOOL StartWorker(
    BrotliWorkerHandle* handle, BrotliParallelWorker* worker) {
  *handle = (HANDLE)_beginthreadex(NULL, 0, RunWorker, worker, 0, NULL);
  return TO_BROTLI_BOOL(*handle != NULL);
}

static void JoinWorker(BrotliWorkerHandle handle) {
  if (WaitForSingleObject(handle, INFINITE) != WAIT_OBJECT_0) {
    abort();
  }
  CloseHandle(handle);
}
#else
static void* RunWorker(void* argument) {
  const BrotliParallelWorker* worker = (const BrotliParallelWorker*)argument;
  CompressLane(worker->batch, worker->lane);
  return NULL;
}

static BROTLI_BOOL StartWorker(
    BrotliWorkerHandle* handle, BrotliParallelWorker* worker) {
  return TO_BROTLI_BOOL(pthread_create(handle, NULL, RunWorker, worker) == 0);
}

static void JoinWorker(BrotliWorkerHandle handle) {
  if (pthread_join(handle, NULL) != 0) {
    abort();
  }
}
#endif

static int GetWorkerCount(uint32_t requested, int chunk_count) {
  uint32_t limit = GetOsProcessorCount();
  if (requested < limit) limit = requested;
  if ((uint32_t)BROTLI_PARALLEL_MAX_WORKERS < limit) {
    limit = (uint32_t)BROTLI_PARALLEL_MAX_WORKERS;
  }
  if ((uint32_t)chunk_count < limit) limit = (uint32_t)chunk_count;
  return (int)limit;
}

static BROTLI_BOOL CanStartParallel(const BrotliEncoderState* s) {
  if (sizeof(void*) < 8) return BROTLI_FALSE;
  if (s->is_initialized_) return BROTLI_FALSE;
  if (s->params.max_parallelism <= 1) return BROTLI_FALSE;
  if (s->params.quality != BROTLI_MAX_QUALITY) return BROTLI_FALSE;
  if (s->params.lgwin != BROTLI_DEFAULT_WINDOW) return BROTLI_FALSE;
  if (s->params.large_window) return BROTLI_FALSE;
  if (s->params.mode != BROTLI_MODE_GENERIC) return BROTLI_FALSE;
  if (s->params.lgblock != 0) return BROTLI_FALSE;
  if (s->params.stream_offset != 0) return BROTLI_FALSE;
  if (s->params.disable_literal_context_modeling) return BROTLI_FALSE;
  if (s->params.dist.distance_postfix_bits != 0) return BROTLI_FALSE;
  if (s->params.dist.num_direct_distance_codes != 0) return BROTLI_FALSE;
  if (s->params.dictionary.compound.num_chunks != 0) return BROTLI_FALSE;
  if (s->params.dictionary.contextual.context_based ||
      s->params.dictionary.contextual.num_dictionaries != 1 ||
      s->params.dictionary.contextual.dict[0]->hash_table_words !=
          kStaticDictionaryHashWords ||
      s->params.dictionary.contextual.dict[0]->hash_table_lengths !=
          kStaticDictionaryHashLengths) {
    return BROTLI_FALSE;
  }
  if (s->memory_manager_.alloc_func != BrotliDefaultAllocFunc ||
      s->memory_manager_.free_func != BrotliDefaultFreeFunc) {
    return BROTLI_FALSE;
  }
  return TO_BROTLI_BOOL(
      GetWorkerCount(s->params.max_parallelism, BROTLI_PARALLEL_MAX_CHUNKS) > 1);
}

static void ReleaseBatch(BrotliParallelState* p) {
  if (p->output != NULL) {
    free(p->output);
    p->output = NULL;
  }
  p->output_stride = 0;
  p->chunk_count = 0;
  p->chunk_index = 0;
  p->chunk_offset = 0;
  if (p->holds_lease) {
    p->holds_lease = BROTLI_FALSE;
    ReleaseParallelLease();
  }
}

static void SetParallelTotalOut(const BrotliEncoderState* s, size_t* total_out) {
  if (total_out != NULL) {
    size_t result = (size_t)-1;
    if (s->total_out_ < result) {
      result = (size_t)s->total_out_;
    }
    *total_out = result;
  }
}

static void DrainParallelOutput(
    BrotliEncoderState* s, size_t* available_out, uint8_t** next_out,
    size_t* total_out) {
  BrotliParallelState* p = &s->parallel_;
  while (p->chunk_index < p->chunk_count && *available_out > 0) {
    size_t chunk_len = p->chunk_sizes[p->chunk_index];
    size_t remaining = chunk_len - p->chunk_offset;
    size_t copy = BROTLI_MIN(size_t, remaining, *available_out);
    if (copy > 0) {
      const uint8_t* src = p->output +
          (size_t)p->chunk_index * p->output_stride + p->chunk_offset;
      memcpy(*next_out, src, copy);
      *next_out += copy;
      *available_out -= copy;
      p->chunk_offset += copy;
      s->total_out_ += copy;
    }
    if (p->chunk_offset == chunk_len) {
      p->chunk_index++;
      p->chunk_offset = 0;
    }
  }
  SetParallelTotalOut(s, total_out);
  if (p->chunk_index >= p->chunk_count) {
    ReleaseBatch(p);
  }
}

static int TransitionToSerialWithHistory(BrotliEncoderState* s) {
  BrotliParallelState* p = &s->parallel_;
  BROTLI_BOOL was_continuation =
      TO_BROTLI_BOOL(p->mode == BROTLI_PARALLEL_CONTINUATION);
  p->mode = BROTLI_PARALLEL_SERIAL;
  if (!was_continuation) {
    if (p->history != NULL) {
      free(p->history);
      p->history = NULL;
    }
    return 0;
  }
  s->params.stream_offset = BROTLI_PARALLEL_WINDOW_SIZE;
  if (p->history != NULL) {
    BROTLI_BOOL primed = BrotliEncoderPrimeStreamHistory(
        s, p->history, BROTLI_PARALLEL_HISTORY_LENGTH);
    free(p->history);
    p->history = NULL;
    if (!primed) {
      return -1;
    }
  }
  return 0;
}

static BROTLI_BOOL RunParallelBatch(
    BrotliEncoderState* s, size_t* available_in, const uint8_t** next_in) {
  BrotliParallelState* p = &s->parallel_;
  size_t batch_len = (*available_in > BROTLI_PARALLEL_MAX_BATCH)
      ? BROTLI_PARALLEL_MAX_BATCH
      : *available_in;
  int chunk_count = (batch_len < BROTLI_PARALLEL_FOUR_CHUNK_THRESHOLD)
      ? 2
      : BROTLI_PARALLEL_MAX_CHUNKS;
  int worker_count = GetWorkerCount(s->params.max_parallelism, chunk_count);
  BROTLI_BOOL has_predecessor =
      TO_BROTLI_BOOL(p->mode == BROTLI_PARALLEL_CONTINUATION);
  size_t max_chunk = (batch_len + (size_t)chunk_count - 1) / (size_t)chunk_count;
  size_t max_compressed = BrotliEncoderMaxCompressedSize(max_chunk);
  size_t stride;
  size_t total_output_size;
  uint8_t* output = NULL;
  uint8_t* history = p->history;
  BROTLI_BOOL allocated_history = BROTLI_FALSE;
  BrotliParallelBatch batch;
  BrotliParallelWorker workers[BROTLI_PARALLEL_MAX_WORKERS - 1];
  BrotliWorkerHandle handles[BROTLI_PARALLEL_MAX_WORKERS - 1];
  int started = 0;
  int i;
  BROTLI_BOOL success;

  if (worker_count <= 1 || max_compressed == 0) {
    return BROTLI_FALSE;
  }
  if (max_compressed > BROTLI_SIZE_MAX - BROTLI_PARALLEL_CHUNK_OVERHEAD) {
    return BROTLI_FALSE;
  }
  stride = max_compressed + BROTLI_PARALLEL_CHUNK_OVERHEAD;
  if (stride > BROTLI_SIZE_MAX / (size_t)chunk_count) {
    return BROTLI_FALSE;
  }
  total_output_size = stride * (size_t)chunk_count;

  if (!TryAcquireParallelLease()) {
    return BROTLI_FALSE;
  }

  if (history == NULL) {
    history = (uint8_t*)malloc(BROTLI_PARALLEL_HISTORY_LENGTH);
    if (history == NULL) {
      ReleaseParallelLease();
      return BROTLI_FALSE;
    }
    allocated_history = BROTLI_TRUE;
  }

  output = (uint8_t*)malloc(total_output_size);
  if (output == NULL) {
    if (allocated_history) free(history);
    ReleaseParallelLease();
    return BROTLI_FALSE;
  }

  memset(p->chunk_sizes, 0, sizeof(p->chunk_sizes));
  batch.source = *next_in;
  batch.history = has_predecessor ? history : NULL;
  batch.output = output;
  batch.chunk_sizes = p->chunk_sizes;
  batch.source_len = batch_len;
  batch.history_len = has_predecessor ? BROTLI_PARALLEL_HISTORY_LENGTH : 0;
  batch.output_stride = stride;
  batch.chunk_count = chunk_count;
  batch.worker_count = worker_count;
  batch.has_predecessor = has_predecessor;

  for (i = 1; i < worker_count; i++) {
    workers[started].batch = &batch;
    workers[started].lane = i;
    if (!StartWorker(&handles[started], &workers[started])) {
      break;
    }
    started++;
  }

  success = TO_BROTLI_BOOL(started == worker_count - 1);
  if (success) {
    CompressLane(&batch, 0);
  }

  /* Every worker must finish before this call returns and unpins *next_in. */
  for (i = 0; i < started; i++) {
    JoinWorker(handles[i]);
  }

  if (success) {
    for (i = 0; i < chunk_count; i++) {
      if (p->chunk_sizes[i] == 0) {
        success = BROTLI_FALSE;
        break;
      }
    }
  }

  if (!success) {
    free(output);
    if (allocated_history) free(history);
    ReleaseParallelLease();
    return BROTLI_FALSE;
  }

  memcpy(history, *next_in + batch_len - BROTLI_PARALLEL_HISTORY_LENGTH,
      BROTLI_PARALLEL_HISTORY_LENGTH);
  p->history = history;
  p->output = output;
  p->output_stride = stride;
  p->chunk_count = chunk_count;
  p->chunk_index = 0;
  p->chunk_offset = 0;
  p->mode = BROTLI_PARALLEL_CONTINUATION;
  p->holds_lease = BROTLI_TRUE;

  *next_in += batch_len;
  *available_in -= batch_len;
  s->total_in_ += batch_len;
  return BROTLI_TRUE;
}

BROTLI_BOOL BrotliParallelSetMaxParallelism(
    BrotliEncoderState* s, uint32_t value) {
  if (sizeof(void*) < 8 || value < 1) {
    return BROTLI_FALSE;
  }
  s->params.max_parallelism = value;
  s->parallel_.mode =
      (value > 1) ? BROTLI_PARALLEL_READY : BROTLI_PARALLEL_SERIAL;
  return BROTLI_TRUE;
}

int BrotliParallelCompressStream(
    BrotliEncoderState* s, BrotliEncoderOperation op, size_t* available_in,
    const uint8_t** next_in, size_t* available_out, uint8_t** next_out,
    size_t* total_out) {
  BrotliParallelState* p = &s->parallel_;
  if (p->mode == BROTLI_PARALLEL_SERIAL) {
    return 0;
  }

  while (BROTLI_TRUE) {
    if (p->output != NULL) {
      if (p->chunk_index >= p->chunk_count) {
        ReleaseBatch(p);
      } else {
        DrainParallelOutput(s, available_out, next_out, total_out);
        if (BrotliParallelHasMoreOutput(p) || *available_out == 0) {
          return 1;
        }
      }
    }

    if (*available_in == 0) {
      if (op == BROTLI_OPERATION_PROCESS) {
        return 1;
      }
      if (op == BROTLI_OPERATION_FLUSH &&
          p->mode == BROTLI_PARALLEL_CONTINUATION) {
        return 1;
      }
      if (p->mode == BROTLI_PARALLEL_CONTINUATION) {
        free(p->history);
        p->history = NULL;
        p->mode = BROTLI_PARALLEL_SERIAL;
        s->params.stream_offset = BROTLI_PARALLEL_WINDOW_SIZE;
      } else {
        p->mode = BROTLI_PARALLEL_SERIAL;
      }
      return 0;
    }

    if (op == BROTLI_OPERATION_EMIT_METADATA) {
      if (p->mode == BROTLI_PARALLEL_CONTINUATION) {
        free(p->history);
        p->history = NULL;
        p->mode = BROTLI_PARALLEL_SERIAL;
        s->params.stream_offset = BROTLI_PARALLEL_WINDOW_SIZE;
      } else {
        p->mode = BROTLI_PARALLEL_SERIAL;
      }
      return 0;
    }

    if (p->mode == BROTLI_PARALLEL_READY && !CanStartParallel(s)) {
      p->mode = BROTLI_PARALLEL_SERIAL;
      return 0;
    }

    if (*available_in < BROTLI_PARALLEL_MIN_BATCH) {
      return TransitionToSerialWithHistory(s);
    }

    if (!RunParallelBatch(s, available_in, next_in)) {
      return TransitionToSerialWithHistory(s);
    }
  }
}

const uint8_t* BrotliParallelTakeOutput(BrotliEncoderState* s, size_t* size) {
  BrotliParallelState* p = &s->parallel_;
  size_t chunk_len;
  size_t remaining;
  size_t consumed;
  const uint8_t* result;

  if (p->output == NULL) {
    return NULL;
  }
  if (p->chunk_index >= p->chunk_count) {
    ReleaseBatch(p);
    return NULL;
  }

  chunk_len = p->chunk_sizes[p->chunk_index];
  remaining = chunk_len - p->chunk_offset;
  consumed = (*size != 0 && *size < remaining) ? *size : remaining;
  result = p->output +
      (size_t)p->chunk_index * p->output_stride + p->chunk_offset;
  p->chunk_offset += consumed;
  s->total_out_ += consumed;
  if (p->chunk_offset == chunk_len) {
    p->chunk_index++;
    p->chunk_offset = 0;
  }
  *size = consumed;
  return result;
}

#if defined(__cplusplus) || defined(c_plusplus)
}  /* extern "C" */
#endif

#endif  /* BROTLI_ENABLE_PARALLEL */

#if defined(__cplusplus) || defined(c_plusplus)
extern "C" {
#endif

void BrotliParallelInit(BrotliParallelState* p) {
  memset(p, 0, sizeof(*p));
}

void BrotliParallelCleanup(BrotliParallelState* p) {
#if defined(BROTLI_ENABLE_PARALLEL)
  ReleaseBatch(p);
  if (p->history != NULL) {
    free(p->history);
    p->history = NULL;
  }
  p->mode = BROTLI_PARALLEL_SERIAL;
#else
  (void)p;
#endif
}

BROTLI_BOOL BrotliParallelHasMoreOutput(const BrotliParallelState* p) {
  return TO_BROTLI_BOOL(
      p->output != NULL && p->chunk_index < p->chunk_count);
}

#if defined(__cplusplus) || defined(c_plusplus)
}  /* extern "C" */
#endif
