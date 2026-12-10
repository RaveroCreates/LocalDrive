"""THROWAWAY in-memory block-cache correctness/trace model, NOT a storage engine.
Run: python prototypes/cache_model.py --output docs/research/results/cache-model.json
No network/disk data cache, journal, Windows mount, game traces or recovery proof.
The modeled budget counts block payload only; metadata/temporary buffers are excluded.
"""
import argparse
from collections import OrderedDict
import hashlib
import json
from pathlib import Path
import random
import sys
import time
import unittest


class Backpressure(Exception):
    pass


class Cache:
    def __init__(self, slots=4, block_size=4096):
        self.slots = slots
        self.block_size = block_size
        self.cache = OrderedDict()
        self.objects = {}  # Simulated remote immutable objects, NOT local cache usage.
        self.mapping = {}  # Simulated committed remote root.
        self.dirty = set()
        self.generation = {}
        self.peak_slots = 0

    def reserve(self, index):
        if index in self.cache:
            self.cache.move_to_end(index)
            return
        if len(self.cache) == self.slots:
            victim = next((i for i in self.cache if i not in self.dirty), None)
            if victim is None:
                raise Backpressure('all payload slots dirty; caller must drain or fail')
            del self.cache[victim]

    def read_block(self, index):
        if index not in self.cache:
            self.reserve(index)
            digest = self.mapping.get(index)
            value = self.objects[digest] if digest else bytes(self.block_size)
            if digest and hashlib.sha256(value).hexdigest() != digest:
                raise ValueError('checksum mismatch')
            self.cache[index] = value
            self.peak_slots = max(self.peak_slots, len(self.cache))
        self.cache.move_to_end(index)
        return self.cache[index]

    def write(self, offset, value):
        # shortcut: only single-block writes, extend after real engine design approval.
        index, start = divmod(offset, self.block_size)
        if offset < 0 or start + len(value) > self.block_size:
            raise ValueError('invalid single-block write')
        current = bytearray(self.read_block(index))
        current[start:start+len(value)] = value
        self.cache[index] = bytes(current)
        self.dirty.add(index)
        self.generation[index] = self.generation.get(index, 0) + 1

    def begin_upload(self, index):
        value = self.cache[index]
        return index, self.generation[index], value, hashlib.sha256(value).hexdigest()

    def complete_upload(self, upload, publish=True):
        index, generation, value, digest = upload
        if hashlib.sha256(value).hexdigest() != digest:
            raise ValueError('upload checksum mismatch')
        self.objects[digest] = value
        if not publish or self.generation.get(index) != generation:
            return  # Neither an orphan object nor a stale acknowledgment makes data clean.
        self.mapping[index] = digest
        self.dirty.discard(index)

    def drain(self):
        for index in sorted(self.dirty):
            self.complete_upload(self.begin_upload(index))


class Checks(unittest.TestCase):
    def test_dirty_exhaustion_preserves_data(self):
        c = Cache()
        for i in range(4): c.write(i*4096, bytes([i+1]))
        before = dict(c.cache)
        with self.assertRaises(Backpressure): c.write(4*4096, b'x')
        self.assertEqual(dict(c.cache), before)
        self.assertEqual(c.dirty, set(range(4)))
        c.drain(); c.write(4*4096, b'x')
        self.assertLessEqual(c.peak_slots, 4)

    def test_upload_failure_and_unpublished_root_remain_dirty(self):
        c = Cache(1); c.write(0, b'a')
        upload = c.begin_upload(0)  # No completion models a disconnected upload.
        with self.assertRaises(Backpressure): c.read_block(1)
        c.complete_upload(upload, publish=False)
        self.assertEqual(c.dirty, {0})
        with self.assertRaises(Backpressure): c.read_block(1)
        c.complete_upload(upload)
        self.assertFalse(c.dirty)

    def test_repeated_completion_is_idempotent(self):
        c = Cache(1); c.write(0, b'a'); upload = c.begin_upload(0)
        c.complete_upload(upload); c.complete_upload(upload)
        self.assertFalse(c.dirty)
        self.assertEqual(c.objects[c.mapping[0]][:1], b'a')

    def test_stale_upload_cannot_clean_new_write(self):
        c = Cache(1); c.write(0, b'a'); old = c.begin_upload(0)
        c.write(0, b'b'); c.complete_upload(old)
        self.assertEqual(c.dirty, {0}); self.assertNotIn(0, c.mapping)
        c.drain(); self.assertEqual(c.objects[c.mapping[0]][:1], b'b')

    def test_reversed_upload_completions_keep_latest_root(self):
        c = Cache(1); c.write(0, b'a'); old = c.begin_upload(0)
        c.write(0, b'b'); new = c.begin_upload(0)
        c.complete_upload(new); c.complete_upload(old)
        self.assertEqual(c.objects[c.mapping[0]][:1], b'b')

    def test_sparse_and_random_partial_writes_larger_than_cache(self):
        c = Cache(); expected = bytearray(64*4096); rng = random.Random(41)
        for _ in range(2000):
            block = rng.randrange(64); start = rng.randrange(4096-64)
            offset = block*4096+start; value = rng.randbytes(64)
            try: c.write(offset, value)
            except Backpressure: c.drain(); c.write(offset, value)
            expected[offset:offset+64] = value
        c.drain(); c.cache.clear()
        self.assertEqual(b''.join(c.read_block(i) for i in range(64)), expected)
        self.assertEqual(c.read_block((150*1024**3)//4096-1), bytes(4096))
        self.assertLessEqual(c.peak_slots, 4)

    def test_corrupt_remote_block_fails_closed(self):
        c = Cache(); c.write(0, b'good'); c.drain(); c.cache.clear()
        c.objects[c.mapping[0]] = b'bad'
        with self.assertRaises(ValueError): c.read_block(0)

    def test_invalid_write_rejected_without_mutation(self):
        c = Cache()
        for offset, value in [(-1, b'x'), (4095, b'xx')]:
            with self.assertRaises(ValueError): c.write(offset, value)
        self.assertFalse(c.cache); self.assertFalse(c.dirty)


def trace(budget_gib, block_kib):
    block = block_kib*1024; capacity = budget_gib*1024**3//block
    total = 150*1024**3//block; lru = OrderedDict(); hits = misses = 0
    def access(index):
        nonlocal hits, misses
        if index in lru: hits += 1; lru.move_to_end(index)
        else:
            misses += 1
            if len(lru) == capacity: lru.popitem(last=False)
            lru[index] = None
    # One verification scan, ten passes over a synthetic 32 MiB startup set,
    # then uniform random access. Not an observed game or Steam workload.
    for i in range(total): access(i)
    for _ in range(10):
        for i in range(32*1024**2//block): access(i)
    rng = random.Random(42)
    for _ in range(10000): access(rng.randrange(total))
    return {'budget_gib':budget_gib, 'block_kib':block_kib,
            'hits':hits, 'misses':misses, 'hit_ratio':hits/(hits+misses),
            'modeled_payload_peak_bytes':min(total,capacity)*block,
            'modeled_download_bytes':misses*block,
            'note':'LRU read-only model; one object GET per miss, no prefetch, latency or metadata cost.'}


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--output', type=Path, required=True); args = p.parse_args()
    start = time.perf_counter()
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(Checks)
    result = unittest.TextTestRunner(verbosity=2).run(suite)
    report = {'prototype':'in-memory-cache-model',
              'utc':time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime()),
              'checks_run':result.testsRun, 'failures':len(result.failures), 'errors':len(result.errors),
              'traces':[trace(g,b) for g in [1,2,10] for b in [256,1024,4096]],
              'wall_seconds':time.perf_counter()-start,
              'not_implemented':['persistent journal','real crash recovery','real concurrency',
                'filesystem or block-device adapter','strict physical disk accounting',
                'network/provider','adaptive/predictive prefetch','gameplay']}
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, indent=2)+'\n', encoding='utf-8')
    print(json.dumps(report, indent=2))
    return int(not result.wasSuccessful())

if __name__ == '__main__': sys.exit(main())
