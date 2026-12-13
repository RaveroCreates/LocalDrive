package main

import (
	"crypto/aes"
	"crypto/cipher"
	"crypto/sha256"
	"io"
	"math"
	"sort"
	"time"
)

const minTransferTimeout = 2 * time.Minute
const maxTransferTimeout = time.Hour
const KiBPerSecond = 1024.0
const MiBPerSecond = 1024 * KiBPerSecond

func fillDeterministic(seed []byte, offset int64, dst []byte) {
	key := sha256.Sum256(seed)
	block, _ := aes.NewCipher(key[:])
	var iv [aes.BlockSize]byte
	counter := uint64(offset / aes.BlockSize)
	for i := 0; i < 8; i++ {
		iv[15-i] = byte(counter)
		counter >>= 8
	}
	stream := cipher.NewCTR(block, iv[:])
	if skip := int(offset % aes.BlockSize); skip != 0 {
		var discard [aes.BlockSize]byte
		stream.XORKeyStream(discard[:skip], discard[:skip])
	}
	clear(dst)
	stream.XORKeyStream(dst, dst)
}

type deterministicReader struct {
	seed   []byte
	offset int64
}

func (r *deterministicReader) Read(p []byte) (int, error) {
	fillDeterministic(r.seed, r.offset, p)
	r.offset += int64(len(p))
	return len(p), nil
}

func deterministicPayloadReader(seed []byte, size int64) *io.LimitedReader {
	return &io.LimitedReader{R: &deterministicReader{seed: seed}, N: size}
}

func percentile(values []float64, p float64) float64 {
	if len(values) == 0 {
		return 0
	}
	copy := append([]float64(nil), values...)
	sort.Float64s(copy)
	i := int(math.Ceil(p*float64(len(copy)))) - 1
	if i < 0 {
		i = 0
	}
	if i >= len(copy) {
		i = len(copy) - 1
	}
	return copy[i]
}

func uploadTimeout(size int64) time.Duration { return transferTimeout(size, 0) }

func transferTimeout(size int64, observedBytesPerSecond float64) time.Duration {
	rate := observedBytesPerSecond * .5
	if rate < 128*1024 {
		rate = 128 * 1024
	}
	d := 45*time.Second + time.Duration(float64(size)/rate*2.5*float64(time.Second))
	if d < minTransferTimeout {
		d = minTransferTimeout
	}
	if d > maxTransferTimeout {
		d = maxTransferTimeout
	}
	return d
}
