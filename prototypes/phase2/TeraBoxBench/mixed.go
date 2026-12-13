package main

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"io"
	"math/rand"
	"sync/atomic"
	"time"

	"github.com/rclone/rclone/backend/terabox"
	"github.com/rclone/rclone/fs"
)

func mixed(l *logger, s *terabox.BenchSession, root, run string, objects []savedObject) ([]savedObject, error) {
	l.set("mixed-upload-read", "")
	if err := s.BeginUploadStage("mixed-upload-read", 4*128*MiB, 4); err != nil { return nil, fail(l, "upload-budget-start-failed", err) }
	start := time.Now()
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	var reads atomic.Int64
	var readErr atomic.Value
	done := make(chan struct{})
	go func() {
		defer close(done)
		rng := rand.New(rand.NewSource(808))
		for i := 0; i < 256; i++ {
			o := objects[rng.Intn(len(objects))]
			n := int64(64 << 10)
			off := rng.Int63n(o.Size - n + 1)
			rctx, stop := context.WithTimeout(ctx, 30*time.Second)
			obj, err := s.Object(rctx, root+"/"+o.Name)
			if err == nil && obj.Size() != o.Size {
				err = errors.New("metadata size mismatch")
			}
			if err == nil {
				var body io.ReadCloser
				body, err = obj.Open(rctx, &fs.RangeOption{Start: off, End: off + n - 1})
				if err == nil {
					got := make([]byte, n)
					_, err = io.ReadFull(body, got)
					_ = body.Close()
					want := make([]byte, n)
					fillDeterministic([]byte(o.Seed), off, want)
					if err == nil && !bytes.Equal(got, want) {
						err = errors.New("range mismatch")
					}
				}
			}
			stop()
			if err != nil {
				readErr.Store(err)
				cancel()
				return
			}
			reads.Add(1)
		}
	}()

	batch := make([]savedObject, 0, 4)
	for i := 0; i < 4; i++ {
		name := fmt.Sprintf("mixed-128MiB-%d.bin", i)
		seed := fmt.Sprintf("%s/mixed/%d", run, i)
		o, err := uploadWithParent(ctx, l, s, root, name, seed, 128*MiB)
		if err != nil {
			cancel()
			<-done
			if readErr.Load() != nil {
				return nil, fail(l, "mixed-range-failed", readErr.Load().(error))
			}
			return nil, err
		}
		batch = append(batch, o)
	}
	metrics, err := s.EndUploadStage()
	if err != nil { cancel(); <-done; return nil, fail(l, "upload-budget-failed", err) }
	l.emit("upload-budget-passed", metrics)
	<-done
	if err := readErr.Load(); err != nil {
		return nil, fail(l, "mixed-range-failed", err.(error))
	}
	for _, o := range batch {
		l.set("mixed-upload-read", o.Name)
		if err := verify(l, s, root, o); err != nil {
			return nil, err
		}
	}
	l.emit("mixed-stage-passed", map[string]any{"uploadedBytes": 512 * MiB, "concurrentCorrectRangeReads": reads.Load(), "durationMS": time.Since(start).Milliseconds()})
	return batch, nil
}
