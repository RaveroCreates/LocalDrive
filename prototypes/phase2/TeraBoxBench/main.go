package main

import (
	"bufio"
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"math/rand"
	"mime"
	"mime/multipart"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"runtime"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/rclone/rclone/backend/terabox"
	"github.com/rclone/rclone/fs"
)

const KiB int64 = 1 << 10
const MiB int64 = 1 << 20

var runIDPattern = regexp.MustCompile(`^[a-f0-9]{32}$`)
var readTestNamePattern = regexp.MustCompile(`^[a-z0-9][a-z0-9-]{0,31}$`)

type priorObject struct {
	RunID  string `json:"runId"`
	Name   string `json:"name"`
	Size   int64  `json:"size"`
	SHA256 string `json:"sha256"`
}
type resumePlan struct {
	RunID            string         `json:"runId"`
	NextStage        string         `json:"nextStage"`
	CompletedObjects []savedObject  `json:"completedObjects"`
	PendingObjects   []savedObject  `json:"pendingObjects"`
	ReadTests        []readTestSpec `json:"readTests,omitempty"`
	TransportProfile string         `json:"transportProfile,omitempty"`
	MaxConnections   int            `json:"maxConnections,omitempty"`
	BatchLinks       bool           `json:"batchLinks,omitempty"`
	MultiRange       bool           `json:"multiRange,omitempty"`
}
type readTestSpec struct {
	Name        string `json:"name"`
	Mode        string `json:"mode"`
	RangeBytes  int64  `json:"rangeBytes"`
	Reads       int    `json:"reads"`
	Concurrency int    `json:"concurrency"`
	PauseMS     int    `json:"pauseMs,omitempty"`
}
type authInput struct {
	Origin           string                       `json:"origin"`
	Cookies          map[string]map[string]string `json:"cookies"`
	Token            string                       `json:"token"`
	RunID            string                       `json:"runId"`
	CleanupRunIDs    []string                     `json:"cleanupRunIds,omitempty"`
	ResumeObject     *priorObject                 `json:"resumeObject,omitempty"`
	ResumePlan       *resumePlan                  `json:"resumePlan,omitempty"`
	SkipVerified1MiB bool                         `json:"skipVerified1MiB,omitempty"`
}

func singleStageSizes(skipVerifiedFirst bool) []int64 {
	stages := []int64{1, 16, 64, 128, 256}
	if skipVerifiedFirst {
		return stages[1:]
	}
	return stages
}
func validateResumePlan(currentRun string, p *resumePlan) error {
	if p == nil {
		return nil
	}
	if isRandomReadStage(p.NextStage) {
		if !runIDPattern.MatchString(p.RunID) || p.RunID == currentRun || len(p.PendingObjects) != 0 || len(p.CompletedObjects) < 2 {
			return errors.New("invalid random-read plan")
		}
		seen := map[string]bool{}
		has128, has256 := false, false
		for _, o := range p.CompletedObjects {
			var size int64
			var seed string
			switch o.Name {
			case "single-128MiB.bin":
				size, seed, has128 = 128*MiB, p.RunID+"/single-128MiB/0", true
			case "single-256MiB.bin":
				size, seed, has256 = 256*MiB, p.RunID+"/single-256MiB/0", true
			default:
				var i int
				for _, stage := range []string{"eight-128MiB", "eight-256MiB"} {
					if _, err := fmt.Sscanf(o.Name, stage+"-%02d.bin", &i); err == nil && i >= 0 && i < 8 && o.Name == fmt.Sprintf("%s-%02d.bin", stage, i) {
						mib := int64(128)
						seedRun := p.RunID
						if stage == "eight-256MiB" {
							mib = 256
							suffix := fmt.Sprintf("/%s/%02d", stage, i)
							seedRun = strings.TrimSuffix(o.Seed, suffix)
							if !runIDPattern.MatchString(seedRun) {
								return errors.New("invalid random-read source seed")
							}
						}
						size, seed = mib*MiB, fmt.Sprintf("%s/%s/%02d", seedRun, stage, i)
						has128 = has128 || mib == 128
						has256 = has256 || mib == 256
						break
					}
				}
			}
			if size == 0 || seen[o.Name] || o.Size != size || o.Seed != seed || len(o.SHA256) != 64 {
				return errors.New("invalid random-read object")
			}
			if _, err := hex.DecodeString(o.SHA256); err != nil {
				return errors.New("invalid random-read digest")
			}
			seen[o.Name] = true
		}
		if !has128 || !has256 {
			return errors.New("random-read plan needs both object sizes")
		}
		if p.NextStage == "read-tests" {
			return validateReadTests(p.ReadTests)
		}
		if p.NextStage == "transport-audit" {
			if p.TransportProfile != "http1" && p.TransportProfile != "http2" || p.MaxConnections < 1 || p.MaxConnections > 2 {
				return errors.New("invalid transport audit profile")
			}
			if !p.BatchLinks || !p.MultiRange {
				return errors.New("transport audit requires bounded read-only capability probes")
			}
			return validateReadTests(p.ReadTests)
		}
		if len(p.ReadTests) != 0 {
			return errors.New("unexpected configured read tests")
		}
		return nil
	}
	if !runIDPattern.MatchString(p.RunID) || p.RunID == currentRun || p.NextStage != "eight-256MiB" || len(p.CompletedObjects) != 11 || len(p.PendingObjects) != 1 {
		return errors.New("invalid benchmark resume plan")
	}
	seen := map[string]bool{}
	all := append(append([]savedObject(nil), p.CompletedObjects...), p.PendingObjects...)
	for _, o := range all {
		var size int64
		var seed string
		switch o.Name {
		case "single-16MiB.bin":
			size, seed = 16*MiB, p.RunID+"/single-16MiB/0"
		case "single-64MiB.bin":
			size, seed = 64*MiB, p.RunID+"/single-64MiB/0"
		case "single-128MiB.bin":
			size, seed = 128*MiB, p.RunID+"/single-128MiB/0"
		case "single-256MiB.bin":
			size, seed = 256*MiB, p.RunID+"/single-256MiB/0"
		default:
			var i int
			if _, err := fmt.Sscanf(o.Name, "eight-128MiB-%02d.bin", &i); err != nil || i < 0 || i > 7 || o.Name != fmt.Sprintf("eight-128MiB-%02d.bin", i) {
				return errors.New("invalid benchmark resume object")
			}
			size, seed = 128*MiB, fmt.Sprintf("%s/eight-128MiB/%02d", p.RunID, i)
		}
		if seen[o.Name] || o.Size != size || o.Seed != seed || len(o.SHA256) != 64 {
			return errors.New("invalid benchmark resume object")
		}
		if _, err := hex.DecodeString(o.SHA256); err != nil {
			return errors.New("invalid benchmark resume digest")
		}
		seen[o.Name] = true
	}
	if !seen["eight-128MiB-07.bin"] {
		return errors.New("resume plan lacks pending object")
	}
	for _, o := range p.PendingObjects {
		if o.Name != "eight-128MiB-07.bin" {
			return errors.New("unexpected pending benchmark object")
		}
	}
	return nil
}
func isRandomReadStage(stage string) bool {
	return stage == "random-read-test" || stage == "random-read-256k-1m" || stage == "read-tests" || stage == "transport-audit"
}
func loadConfiguredReadTests(outDir string) ([]readTestSpec, error) {
	path := filepath.Join(filepath.Dir(outDir), "resume-benchmark.json")
	file, err := os.Open(path)
	if err != nil {
		return nil, errors.New("configured read tests unavailable")
	}
	defer file.Close()
	data, err := io.ReadAll(io.LimitReader(file, (64<<10)+1))
	if err != nil || len(data) > 64<<10 {
		return nil, errors.New("configured read tests invalid")
	}
	var plan struct {
		ReadTests []readTestSpec `json:"readTests"`
	}
	if err = json.Unmarshal(data, &plan); err != nil {
		return nil, errors.New("configured read tests invalid")
	}
	return plan.ReadTests, nil
}
func loadTransportAuditPlan(outDir string, current *resumePlan) error {
	path := filepath.Join(filepath.Dir(outDir), "resume-benchmark.json")
	data, err := os.ReadFile(path)
	if err != nil || len(data) > 64<<10 {
		return errors.New("transport audit plan unavailable")
	}
	var configured resumePlan
	if json.Unmarshal(data, &configured) != nil || configured.RunID != current.RunID || configured.NextStage != "transport-audit" {
		return errors.New("transport audit plan invalid")
	}
	current.TransportProfile = configured.TransportProfile
	current.MaxConnections = configured.MaxConnections
	current.BatchLinks = configured.BatchLinks
	current.MultiRange = configured.MultiRange
	current.ReadTests = configured.ReadTests
	return nil
}
func validateReadTests(tests []readTestSpec) error {
	if len(tests) == 0 || len(tests) > 8 {
		return errors.New("invalid read-test count")
	}
	seen := make(map[string]bool, len(tests))
	for _, test := range tests {
		if !readTestNamePattern.MatchString(test.Name) || seen[test.Name] || test.RangeBytes < KiB || test.RangeBytes > 32*MiB || test.Reads < 1 || test.Reads > 25 || test.Concurrency < 1 || test.Concurrency > 4 || test.Concurrency > test.Reads {
			return errors.New("read-test exceeds configured bounds")
		}
		if test.Mode != "random" && test.Mode != "adjacent" && test.Mode != "concurrent" && test.Mode != "reuse" && test.Mode != "streaming" {
			return errors.New("invalid read-test mode")
		}
		if test.RangeBytes*int64(test.Concurrency) > 64*MiB {
			return errors.New("read-test exceeds memory bound")
		}
		if test.Mode != "concurrent" && test.Concurrency != 1 {
			return errors.New("only concurrent tests may use multiple workers")
		}
		if test.Mode == "reuse" && (test.Reads != 2 || test.PauseMS < 0 || test.PauseMS > 120000) || test.Mode != "reuse" && test.PauseMS != 0 {
			return errors.New("invalid signed-link reuse test")
		}
		if test.Mode == "streaming" && (test.Reads != 1 || test.Concurrency != 1) {
			return errors.New("streaming probe must be a single bounded read")
		}
		seen[test.Name] = true
	}
	return nil
}

func validatePriorObject(currentRun string, o *priorObject) error {
	if o == nil {
		return nil
	}
	if !runIDPattern.MatchString(o.RunID) || o.RunID == currentRun || o.Name != "single-1MiB.bin" || o.Size != MiB || len(o.SHA256) != 64 {
		return errors.New("invalid prior benchmark object")
	}
	if _, err := hex.DecodeString(o.SHA256); err != nil {
		return errors.New("invalid prior benchmark digest")
	}
	return nil
}

type savedObject struct {
	Name   string `json:"name"`
	Size   int64  `json:"size"`
	SHA256 string `json:"sha256"`
	Seed   string `json:"seed"`
}
type event struct {
	Time   string `json:"time"`
	Kind   string `json:"kind"`
	Stage  string `json:"stage,omitempty"`
	Object string `json:"object,omitempty"`
	Data   any    `json:"data,omitempty"`
}
type stageStats struct {
	Requests      int       `json:"requests"`
	RangeRequests int       `json:"rangeRequests"`
	RangeRetries  int       `json:"rangeRetries"`
	Failed        int       `json:"failed"`
	Reused        int       `json:"reusedConnections"`
	LatencyMS     []float64 `json:"-"`
	TTFBMS        []float64 `json:"-"`
	BodyMS        []float64 `json:"-"`
	RequestBytes  int64     `json:"requestBytes"`
	ResponseBytes int64     `json:"responseBytes"`
}
type logger struct {
	mu               sync.Mutex
	stage, object    string
	events, requests *os.File
	all              map[string]*stageStats
	routes           map[string]*stageStats
	stdout           *bufio.Writer
	recentRate       float64
	uploadRates      []float64
	downloadRates    []float64
	uploadedBytes    int64
}

func (l *logger) emit(kind string, data any) {
	l.mu.Lock()
	defer l.mu.Unlock()
	e := event{Time: time.Now().UTC().Format(time.RFC3339Nano), Kind: kind, Stage: l.stage, Object: l.object, Data: data}
	b, _ := json.Marshal(e)
	_, _ = l.events.Write(append(b, '\n'))
	_, _ = l.stdout.Write(append(b, '\n'))
	_ = l.stdout.Flush()
}
func (l *logger) set(stage, object string) {
	l.mu.Lock()
	l.stage, l.object = stage, object
	l.mu.Unlock()
}
func (l *logger) transferTimeout(size int64) time.Duration {
	l.mu.Lock()
	rate := l.recentRate
	l.mu.Unlock()
	return transferTimeout(size, rate)
}
func (l *logger) recordTransfer(direction string, n int64, elapsed time.Duration) {
	rate := float64(n) / elapsed.Seconds()
	l.mu.Lock()
	defer l.mu.Unlock()
	l.recentRate = rate
	if direction == "upload" {
		l.uploadRates = append(l.uploadRates, rate)
		l.uploadedBytes += n
	} else {
		l.downloadRates = append(l.downloadRates, rate)
	}
}
func addRequestStats(s *stageStats, r terabox.BenchRequest) {
	s.Requests++
	if r.RangeLength > 0 {
		s.RangeRequests++
		if r.Status == 200 {
			s.RangeRetries++
		}
	}
	if r.Status < 200 || r.Status >= 300 || r.Errno != nil && *r.Errno != 0 {
		s.Failed++
	}
	if r.Reused {
		s.Reused++
	}
	s.LatencyMS = append(s.LatencyMS, r.LatencyMS)
	if r.FirstByteMS > 0 {
		s.TTFBMS = append(s.TTFBMS, r.FirstByteMS)
	}
	if r.BodyMS > 0 {
		s.BodyMS = append(s.BodyMS, r.BodyMS)
	}
	s.RequestBytes += r.RequestBytes
	s.ResponseBytes += r.ResponseBytes
}
func (l *logger) request(r terabox.BenchRequest) {
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.stage == "" {
		return
	}
	if l.all[l.stage] == nil {
		l.all[l.stage] = &stageStats{}
	}
	if l.routes[r.Route] == nil {
		l.routes[r.Route] = &stageStats{}
	}
	addRequestStats(l.all[l.stage], r)
	addRequestStats(l.routes[r.Route], r)
	b, _ := json.Marshal(event{Time: time.Now().UTC().Format(time.RFC3339Nano), Kind: "request", Stage: l.stage, Object: l.object, Data: r})
	_, _ = l.requests.Write(append(b, '\n'))
}

type commandMode int

const (
	benchmarkMode commandMode = iota
	checkOnlyMode
)

func parseCommandLine(args []string) (commandMode, string, error) {
	if len(args) == 1 && args[0] != "" && args[0] != "--check-only" {
		return benchmarkMode, args[0], nil
	}
	if len(args) == 2 && args[0] == "--check-only" && args[1] != "" {
		return checkOnlyMode, args[1], nil
	}
	return 0, "", errors.New("expected output directory or --check-only output directory")
}
func main() {
	mode, outDir, err := parseCommandLine(os.Args[1:])
	if err == nil {
		if mode == checkOnlyMode {
			err = checkSession(outDir)
		} else {
			err = run(outDir)
		}
	}
	if err != nil {
		fmt.Fprintln(os.Stderr, "benchmark stopped:", err)
		os.Exit(1)
	}
}
func checkSession(outDir string) error {
	outDir, err := filepath.Abs(outDir)
	if err != nil {
		return err
	}
	if err = os.MkdirAll(outDir, 0700); err != nil {
		return err
	}
	events, err := os.OpenFile(filepath.Join(outDir, "events.jsonl"), os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if err != nil {
		return err
	}
	defer events.Close()
	requests, err := os.OpenFile(filepath.Join(outDir, "requests.jsonl"), os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if err != nil {
		return err
	}
	defer requests.Close()
	log := &logger{events: events, requests: requests, all: map[string]*stageStats{}, routes: map[string]*stageStats{}, stdout: bufio.NewWriter(os.Stdout)}
	var auth authInput
	if err = json.NewDecoder(io.LimitReader(os.Stdin, 1<<20)).Decode(&auth); err != nil {
		return errors.New("session bridge input invalid")
	}
	if !runIDPattern.MatchString(auth.RunID) {
		return errors.New("invalid benchmark run id")
	}
	defer writeSummary(outDir, log, auth.RunID)
	log.set("auth-check-only", "login-check")
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	session, err := terabox.NewBenchSession(ctx, auth.Origin, auth.Cookies, auth.Token, auth.RunID, log.request)
	cancel()
	if err != nil {
		label, code := terabox.SafeBackendError(err)
		log.emit("session-check-failed", map[string]any{"error": label, "errno": code, "transfersStarted": false})
		return errors.New(label)
	}
	session.Close()
	log.emit("session-check-passed", map[string]any{"transfersStarted": false})
	return nil
}
func run(outDir string) (runErr error) {
	outDir, err := filepath.Abs(outDir)
	if err != nil {
		return err
	}
	if err = os.MkdirAll(outDir, 0700); err != nil {
		return err
	}
	events, err := os.OpenFile(filepath.Join(outDir, "events.jsonl"), os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if err != nil {
		return err
	}
	defer events.Close()
	requests, err := os.OpenFile(filepath.Join(outDir, "requests.jsonl"), os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if err != nil {
		return err
	}
	defer requests.Close()
	log := &logger{events: events, requests: requests, all: map[string]*stageStats{}, routes: map[string]*stageStats{}, stdout: bufio.NewWriter(os.Stdout)}
	var auth authInput
	decoder := json.NewDecoder(io.LimitReader(os.Stdin, 1<<20))
	if err = decoder.Decode(&auth); err != nil {
		return errors.New("session bridge input invalid")
	}
	if auth.ResumePlan != nil && auth.ResumePlan.NextStage == "read-tests" && len(auth.ResumePlan.ReadTests) == 0 {
		auth.ResumePlan.ReadTests, err = loadConfiguredReadTests(outDir)
		if err != nil {
			return err
		}
	}
	if auth.ResumePlan != nil && auth.ResumePlan.NextStage == "transport-audit" {
		if err = loadTransportAuditPlan(outDir, auth.ResumePlan); err != nil {
			return err
		}
	}
	if !runIDPattern.MatchString(auth.RunID) {
		return errors.New("invalid benchmark run id")
	}
	if auth.Token == "" {
		return errors.New("provider page token unavailable; reopen the signed-in files page")
	}
	if auth.ResumeObject != nil && auth.ResumePlan != nil {
		return errors.New("conflicting benchmark resume instructions")
	}
	if err = validateResumePlan(auth.RunID, auth.ResumePlan); err != nil {
		return err
	}
	defer writeSummary(outDir, log, auth.RunID)
	remoteRunID := auth.RunID
	if auth.ResumePlan != nil {
		remoteRunID = auth.ResumePlan.RunID
	}
	root := "/LocalDriveV2Research/ldv2-bench-" + remoteRunID
	var session *terabox.BenchSession
	rootMayExist, cleanupAttempted := auth.ResumePlan != nil && !isRandomReadStage(auth.ResumePlan.NextStage), false
	defer func() {
		if session != nil && rootMayExist && runErr != nil && !cleanupAttempted {
			cleanupAttempted = true
			cleanupCtx, stop := context.WithTimeout(context.Background(), 30*time.Second)
			cleanupErr := session.Rmdir(cleanupCtx, root)
			stop()
			if cleanupErr == nil {
				log.emit("failure-root-cleaned", map[string]any{"emptyDirectoryOnly": true})
			} else {
				label, code := terabox.SafeBackendError(cleanupErr)
				log.emit("failure-root-cleanup-failed", map[string]any{"error": label, "errno": code})
			}
		}
	}()
	log.set("auth", "login-check")
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	transportOptions := terabox.BenchTransportOptions{}
	if auth.ResumePlan != nil && auth.ResumePlan.NextStage == "transport-audit" {
		transportOptions = terabox.BenchTransportOptions{HTTP1Only: auth.ResumePlan.TransportProfile == "http1", MaxConnsPerHost: auth.ResumePlan.MaxConnections}
	}
	session, err = terabox.NewBenchSessionWithTransportOptions(ctx, auth.Origin, auth.Cookies, auth.Token, remoteRunID, log.request, transportOptions)
	cancel()
	if err != nil {
		label, code := terabox.SafeBackendError(err)
		log.emit("auth-failed", map[string]any{"error": label, "errno": code})
		return errors.New(label)
	}
	defer func() { session.Close() }()
	if auth.ResumePlan != nil && auth.ResumePlan.NextStage == "read-tests" {
		return configuredReadTests(log, session, root, auth.ResumePlan.CompletedObjects, auth.ResumePlan.ReadTests)
	}
	if auth.ResumePlan != nil && auth.ResumePlan.NextStage == "transport-audit" {
		if err := configuredReadTests(log, session, root, auth.ResumePlan.CompletedObjects, auth.ResumePlan.ReadTests); err != nil {
			return err
		}
		if auth.ResumePlan.BatchLinks {
			if err := batchLinkAudit(log, session, root, auth.ResumePlan.CompletedObjects); err != nil {
				return err
			}
		}
		if auth.ResumePlan.MultiRange {
			if err := multiRangeAudit(log, session, root, auth.ResumePlan.CompletedObjects); err != nil {
				return err
			}
		}
		log.emit("transport-audit-passed", map[string]any{"profile": auth.ResumePlan.TransportProfile, "maxConnectionsPerHost": auth.ResumePlan.MaxConnections})
		return nil
	}
	if auth.ResumePlan != nil && isRandomReadStage(auth.ResumePlan.NextStage) {
		return randomReadTest(log, session, root, auth.ResumePlan.CompletedObjects, auth.ResumePlan.NextStage)
	}
	resumeFirstStage := auth.SkipVerified1MiB
	if auth.ResumeObject != nil {
		if err = validatePriorObject(auth.RunID, auth.ResumeObject); err != nil {
			return err
		}
		prior := auth.ResumeObject
		log.set("resume-existing-object", prior.Name)
		ctx, cancel = context.WithTimeout(context.Background(), 3*time.Minute)
		err = session.VerifyPriorObject(ctx, prior.RunID, prior.Name, prior.Size, prior.SHA256)
		cancel()
		if err != nil {
			return fail(log, "resume-object-verification-failed", err)
		}
		ctx, cancel = context.WithTimeout(context.Background(), 30*time.Second)
		err = session.RemovePriorObject(ctx, prior.RunID, prior.Name)
		if err == nil {
			err = session.CleanupRunRoot(ctx, prior.RunID)
		}
		cancel()
		if err != nil {
			return fail(log, "resume-object-cleanup-failed", err)
		}
		log.emit("resume-object-verified-cleaned", map[string]any{"runId": prior.RunID, "name": prior.Name, "size": prior.Size, "sha256": strings.ToLower(prior.SHA256)})
		resumeFirstStage = true
	}
	for _, oldRunID := range auth.CleanupRunIDs {
		if !runIDPattern.MatchString(oldRunID) || oldRunID == auth.RunID {
			return errors.New("invalid pending cleanup id")
		}
		if oldRunID == remoteRunID || auth.ResumeObject != nil && oldRunID == auth.ResumeObject.RunID || auth.ResumePlan != nil && isRandomReadStage(auth.ResumePlan.NextStage) {
			continue
		}
		log.set("cleanup-prior-empty-root", oldRunID)
		ctx, cancel = context.WithTimeout(context.Background(), 30*time.Second)
		err = session.CleanupRunRoot(ctx, oldRunID)
		cancel()
		if err != nil {
			return fail(log, "prior-root-cleanup-failed", err)
		}
		log.emit("prior-empty-root-cleaned", map[string]any{"runId": oldRunID})
	}
	objects := make([]savedObject, 0, 26)
	if auth.ResumePlan != nil {
		objects = append(objects, auth.ResumePlan.CompletedObjects...)
		for _, o := range auth.ResumePlan.PendingObjects {
			log.set("resume-plan", o.Name)
			if err = verify(log, session, root, o); err != nil {
				return err
			}
			objects = append(objects, o)
		}
		log.emit("resume-plan-accepted", map[string]any{"runId": remoteRunID, "nextStage": auth.ResumePlan.NextStage, "existingObjects": len(objects)})
	}
	log.set("setup", "directory")
	if auth.ResumePlan == nil {
		rootMayExist = true
		ctx, cancel = context.WithTimeout(context.Background(), 60*time.Second)
		err = session.Mkdir(ctx, root)
		cancel()
		if err != nil {
			return fail(log, "directory-create-failed", err)
		}
	}
	if auth.ResumePlan == nil {
		for _, mib := range singleStageSizes(resumeFirstStage) {
			stage := fmt.Sprintf("single-%dMiB", mib)
			o, e := uploadAndVerify(log, session, root, auth.RunID, stage, 0, mib*MiB)
			if e != nil {
				return e
			}
			objects = append(objects, o)
		}
	}
	for _, spec := range []struct {
		name  string
		count int
		mib   int64
	}{{"eight-128MiB", 8, 128}, {"eight-256MiB", 8, 256}} {
		if auth.ResumePlan != nil && spec.name != auth.ResumePlan.NextStage {
			continue
		}
		if err = session.BeginUploadStage(spec.name, int64(spec.count)*spec.mib*MiB, spec.count); err != nil {
			return fail(log, "upload-budget-start-failed", err)
		}
		batch := make([]savedObject, 0, spec.count)
		for i := 0; i < spec.count; i++ {
			log.set(spec.name, fmt.Sprintf("%02d", i))
			seed := fmt.Sprintf("%s/%s/%02d", auth.RunID, spec.name, i)
			name := fmt.Sprintf("%s-%02d.bin", spec.name, i)
			o, e := upload(log, session, root, name, seed, spec.mib*MiB)
			if e != nil {
				return e
			}
			batch = append(batch, o)
		}
		metrics, budgetErr := session.EndUploadStage()
		if budgetErr != nil {
			return fail(log, "upload-budget-failed", budgetErr)
		}
		log.emit("upload-budget-passed", metrics)
		for _, o := range batch {
			log.set(spec.name, o.Name)
			if e := verify(log, session, root, o); e != nil {
				return e
			}
			objects = append(objects, o)
		}
		log.emit("stage-passed", map[string]any{"files": len(batch), "uploadedBytes": int64(spec.count) * spec.mib * MiB})
	}
	if err = randomRanges(log, session, root, objects, 1000); err != nil {
		return err
	}
	if err = sequentialDownloads(log, session, root, objects); err != nil {
		return err
	}
	extra, err := mixed(log, session, root, auth.RunID, objects)
	if err != nil {
		return err
	}
	objects = append(objects, extra...)
	log.emit("reconnect-start", nil)
	session.Close()
	log.set("reconnect", "login-check")
	ctx, cancel = context.WithTimeout(context.Background(), 30*time.Second)
	session, err = terabox.NewBenchSession(ctx, auth.Origin, auth.Cookies, auth.Token, remoteRunID, log.request)
	cancel()
	if err != nil {
		return fail(log, "reconnect-failed", err)
	}
	for _, o := range objects {
		log.set("reconnect-verify", o.Name)
		if err = verify(log, session, root, o); err != nil {
			return err
		}
	}
	verified := len(objects)
	log.set("cleanup", "disposable-only")
	for _, o := range objects {
		ctx, cancel = context.WithTimeout(context.Background(), 30*time.Second)
		err = session.Remove(ctx, root+"/"+o.Name)
		cancel()
		if err != nil {
			return fail(log, "cleanup-failed", err)
		}
	}
	ctx, cancel = context.WithTimeout(context.Background(), 30*time.Second)
	cleanupAttempted = true
	err = session.Rmdir(ctx, root)
	cancel()
	if err != nil {
		return fail(log, "cleanup-directory-failed", err)
	}
	rootMayExist = false
	log.set("complete", "")
	log.emit("benchmark-passed", map[string]any{"objectsVerified": verified, "temporaryPayloadDiskBytes": 0})
	return nil
}

func uploadAndVerify(l *logger, s *terabox.BenchSession, root, run, stage string, index int, size int64) (savedObject, error) {
	name := fmt.Sprintf("single-%dMiB.bin", size/MiB)
	seed := fmt.Sprintf("%s/%s/%d", run, stage, index)
	l.set(stage, name)
	if err := s.BeginUploadStage(stage, size, 1); err != nil {
		return savedObject{}, fail(l, "upload-budget-start-failed", err)
	}
	o, e := upload(l, s, root, name, seed, size)
	if e != nil {
		return o, e
	}
	metrics, err := s.EndUploadStage()
	if err != nil {
		return o, fail(l, "upload-budget-failed", err)
	}
	l.emit("upload-budget-passed", metrics)
	if e = verify(l, s, root, o); e != nil {
		return o, e
	}
	l.emit("stage-passed", map[string]any{"bytes": size, "sha256": o.SHA256})
	return o, nil
}
func upload(l *logger, s *terabox.BenchSession, root, name, seed string, size int64) (savedObject, error) {
	return uploadWithParent(context.Background(), l, s, root, name, seed, size)
}
func uploadWithParent(parent context.Context, l *logger, s *terabox.BenchSession, root, name, seed string, size int64) (savedObject, error) {
	timeout := l.transferTimeout(size)
	ctx, cancel := context.WithTimeout(parent, timeout)
	defer cancel()
	h := sha256.New()
	bounded := deterministicPayloadReader([]byte(seed), size)
	reader := io.TeeReader(bounded, h)
	start := time.Now()
	if err := s.Upload(ctx, root+"/"+name, size, reader); err != nil {
		return savedObject{}, fail(l, "upload-failed", err)
	}
	if bounded.N != 0 {
		return savedObject{}, fail(l, "upload-length-failed", errors.New("backend stopped before declared payload length"))
	}
	elapsed := time.Since(start)
	o := savedObject{Name: name, Size: size, SHA256: hex.EncodeToString(h.Sum(nil)), Seed: seed}
	rate := float64(size) / elapsed.Seconds()
	l.recordTransfer("upload", size, elapsed)
	l.emit("upload-passed", map[string]any{"name": name, "bytes": size, "sha256": o.SHA256, "durationMS": elapsed.Milliseconds(), "bytesPerSecond": rate, "timeoutMS": timeout.Milliseconds()})
	return o, nil
}
func verify(l *logger, s *terabox.BenchSession, root string, o savedObject) error {
	ctx, cancel := context.WithTimeout(context.Background(), l.transferTimeout(o.Size))
	defer cancel()
	start := time.Now()
	obj, err := s.Object(ctx, root+"/"+o.Name)
	if err != nil {
		return fail(l, "metadata-failed", err)
	}
	if obj.Size() != o.Size {
		return fail(l, "metadata-size-mismatch", errors.New("object size mismatch"))
	}
	body, err := obj.Open(ctx)
	if err != nil {
		return fail(l, "download-failed", err)
	}
	h := sha256.New()
	n, err := io.CopyN(h, body, o.Size)
	if err == nil {
		var b [1]byte
		x, e := body.Read(b[:])
		if x != 0 || e != io.EOF {
			if e == nil {
				e = errors.New("overflow")
			}
			err = e
		}
	}
	_ = body.Close()
	if err != nil || n != o.Size || hex.EncodeToString(h.Sum(nil)) != o.SHA256 {
		return fail(l, "sha256-failed", err)
	}
	elapsed := time.Since(start)
	l.recordTransfer("download", n, elapsed)
	l.emit("sha256-passed", map[string]any{"bytes": n, "sha256": o.SHA256, "durationMS": elapsed.Milliseconds(), "bytesPerSecond": float64(n) / elapsed.Seconds()})
	return nil
}
func fail(l *logger, kind string, err error) error {
	label, code := terabox.SafeBackendError(err)
	l.emit(kind, map[string]any{"error": label, "errno": code})
	return errors.New(label)
}

type readJob struct {
	object fs.Object
	spec   savedObject
	offset int64
}
type readResult struct {
	latencyMS    float64
	firstChunkMS float64
	err          error
}
type readPerformance struct {
	Reads                             int     `json:"reads"`
	Concurrency                       int     `json:"concurrency"`
	AverageThroughputBytesPerSecond   float64 `json:"averageThroughputBytesPerSecond"`
	AggregateThroughputBytesPerSecond float64 `json:"aggregateThroughputBytesPerSecond"`
	P95LatencyMS                      float64 `json:"p95LatencyMs"`
	RequestCount                      int     `json:"requestCount"`
	RangeRequestCount                 int     `json:"rangeRequestCount"`
	RetryCount                        int     `json:"retryCount"`
	RetryRate                         float64 `json:"retryRate"`
}

func summarizeReadPerformance(rangeBytes int64, latencies []float64, duration time.Duration, requests, rangeRequests, retries, concurrency int) readPerformance {
	var average float64
	for _, ms := range latencies {
		if ms > 0 {
			average += float64(rangeBytes) * 1000 / ms
		}
	}
	if len(latencies) > 0 {
		average /= float64(len(latencies))
	}
	var retryRate float64
	if len(latencies) > 0 {
		retryRate = float64(retries) / float64(len(latencies))
	}
	var aggregate float64
	if duration > 0 {
		aggregate = float64(rangeBytes*int64(len(latencies))) / duration.Seconds()
	}
	return readPerformance{Reads: len(latencies), Concurrency: concurrency, AverageThroughputBytesPerSecond: average, AggregateThroughputBytesPerSecond: aggregate, P95LatencyMS: percentile(latencies, .95), RequestCount: requests, RangeRequestCount: rangeRequests, RetryCount: retries, RetryRate: retryRate}
}
func stageRequestCounts(l *logger, stage string) (requests, rangeRequests, retries int) {
	l.mu.Lock()
	defer l.mu.Unlock()
	if s := l.all[stage]; s != nil {
		return s.Requests, s.RangeRequests, s.RangeRetries
	}
	return 0, 0, 0
}
func configuredReadTests(l *logger, s *terabox.BenchSession, root string, specs []savedObject, tests []readTestSpec) error {
	if err := validateReadTests(tests); err != nil {
		return err
	}
	cached := make([]fs.Object, len(specs))
	for i, spec := range specs {
		l.set("read-test-setup", spec.Name)
		ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
		obj, err := s.Object(ctx, root+"/"+spec.Name)
		cancel()
		if err != nil {
			return fail(l, "read-test-metadata-failed", err)
		}
		if obj.Size() != spec.Size {
			return fail(l, "read-test-size-mismatch", errors.New("metadata size mismatch"))
		}
		cached[i] = obj
	}
	rng := rand.New(rand.NewSource(517))
	for _, test := range tests {
		jobs := make([]readJob, test.Reads)
		if test.Mode == "adjacent" {
			index := -1
			for i, spec := range specs {
				if spec.Size >= test.RangeBytes*int64(test.Reads) && (index < 0 || spec.Size < specs[index].Size) {
					index = i
				}
			}
			if index < 0 {
				return errors.New("no verified object can contain adjacent read set")
			}
			total := test.RangeBytes * int64(test.Reads)
			base := ((specs[index].Size - total) / 2 / test.RangeBytes) * test.RangeBytes
			for i := range jobs {
				jobs[i] = readJob{object: cached[index], spec: specs[index], offset: base + int64(i)*test.RangeBytes}
			}
		} else {
			eligible := make([]int, 0, len(specs))
			for i, spec := range specs {
				if spec.Size >= test.RangeBytes {
					eligible = append(eligible, i)
				}
			}
			if len(eligible) == 0 {
				return errors.New("no verified object fits configured range")
			}
			for i := range jobs {
				index := eligible[rng.Intn(len(eligible))]
				if test.Mode == "reuse" {
					index = eligible[0]
				}
				spec := specs[index]
				jobs[i] = readJob{object: cached[index], spec: spec, offset: rng.Int63n(spec.Size - test.RangeBytes + 1)}
			}
		}
		if test.Mode == "concurrent" {
			for i := range jobs {
				l.set(test.Name+"-setup", jobs[i].spec.Name)
				ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
				obj, err := s.Object(ctx, root+"/"+jobs[i].spec.Name)
				cancel()
				if err != nil {
					return fail(l, "read-test-metadata-failed", err)
				}
				jobs[i].object = obj
			}
		}
		l.set(test.Name, "")
		stageCtx, cancel := context.WithCancel(context.Background())
		jobCh := make(chan readJob)
		resultCh := make(chan readResult, len(jobs))
		var workers sync.WaitGroup
		for range test.Concurrency {
			workers.Go(func() {
				for job := range jobCh {
					if stageCtx.Err() != nil {
						resultCh <- readResult{err: stageCtx.Err()}
						continue
					}
					readCtx, stop := context.WithTimeout(stageCtx, 3*time.Minute)
					var latency, firstChunk float64
					var err error
					if test.Mode == "streaming" {
						latency, firstChunk, err = readVerifiedRangeStreamingContext(readCtx, job.object, job.spec, job.offset, test.RangeBytes)
					} else {
						latency, err = readVerifiedRangeContext(readCtx, job.object, job.spec, job.offset, test.RangeBytes)
					}
					stop()
					if err != nil {
						cancel()
					}
					resultCh <- readResult{latencyMS: latency, firstChunkMS: firstChunk, err: err}
				}
			})
		}
		go func() { workers.Wait(); close(resultCh) }()
		started := time.Now()
		go func() {
			defer close(jobCh)
			for i, job := range jobs {
				if i > 0 && test.PauseMS > 0 {
					timer := time.NewTimer(time.Duration(test.PauseMS) * time.Millisecond)
					select {
					case <-stageCtx.Done():
						timer.Stop()
						return
					case <-timer.C:
					}
				}
				select {
				case <-stageCtx.Done():
					return
				case jobCh <- job:
				}
			}
		}()
		latencies := make([]float64, 0, len(jobs))
		firstChunks := make([]float64, 0, len(jobs))
		var firstErr error
		for result := range resultCh {
			if result.err != nil {
				if firstErr == nil && !errors.Is(result.err, context.Canceled) {
					firstErr = result.err
				}
				continue
			}
			latencies = append(latencies, result.latencyMS)
			if result.firstChunkMS > 0 {
				firstChunks = append(firstChunks, result.firstChunkMS)
			}
		}
		duration := time.Since(started)
		cancel()
		if firstErr == nil && len(latencies) != len(jobs) {
			firstErr = errors.New("incomplete read stage")
		}
		if firstErr != nil {
			l.emit("read-test-failed", map[string]any{"mode": test.Mode, "rangeBytes": test.RangeBytes, "readsCompleted": len(latencies), "requestedReads": test.Reads, "concurrency": test.Concurrency})
			return fail(l, "read-test-failed", firstErr)
		}
		requests, rangeRequests, retries := stageRequestCounts(l, test.Name)
		metrics := summarizeReadPerformance(test.RangeBytes, latencies, duration, requests, rangeRequests, retries, test.Concurrency)
		l.emit("read-test-passed", map[string]any{"name": test.Name, "mode": test.Mode, "rangeBytes": test.RangeBytes, "durationMS": duration.Milliseconds(), "performance": metrics, "latencyMs": distribution(latencies), "ttfbMs": distribution(stageTTFB(l, test.Name)), "firstChunkLatencyMs": distribution(firstChunks)})
	}
	return nil
}
func batchLinkAudit(l *logger, s *terabox.BenchSession, root string, specs []savedObject) error {
	selected := make([]string, 0, 2)
	for _, item := range specs {
		if item.Size == 128*MiB || item.Size == 256*MiB {
			selected = append(selected, root+"/"+item.Name)
		}
		if len(selected) == 2 {
			break
		}
	}
	if len(selected) != 2 {
		return errors.New("batch link audit requires existing verified 128 and 256 MiB objects")
	}
	l.set("batch-signed-links", "")
	ctx, cancel := context.WithTimeout(context.Background(), 45*time.Second)
	defer cancel()
	summary, err := s.BatchDownloadLinkAudit(ctx, selected)
	if err != nil {
		label, code := terabox.SafeBackendError(err)
		l.emit("batch-link-capability", map[string]any{"status": "not-verified", "error": label, "errno": code, "requestRetried": false})
		if code == nil {
			return fail(l, "batch-link-audit-failed", err)
		}
		return nil
	}
	l.emit("batch-link-capability-passed", summary)
	return nil
}

func multiRangeAudit(l *logger, s *terabox.BenchSession, root string, specs []savedObject) error {
	index := -1
	for i, item := range specs {
		if item.Size == 128*MiB {
			index = i
			break
		}
	}
	if index < 0 {
		return errors.New("multi-range audit requires a verified 128 MiB object")
	}
	spec := specs[index]
	ranges := []terabox.BenchByteRange{{Start: 8*MiB + 17, Length: 4 * KiB}, {Start: 64*MiB + 29, Length: 4 * KiB}}
	l.set("multi-range", spec.Name)
	ctx, cancel := context.WithTimeout(context.Background(), 45*time.Second)
	defer cancel()
	response, err := s.OpenMultiRange(ctx, root+"/"+spec.Name, ranges)
	if err != nil {
		return fail(l, "multi-range-open-failed", err)
	}
	defer response.Body.Close()
	contentType, _, _ := mime.ParseMediaType(response.Header.Get("Content-Type"))
	if response.StatusCode != http.StatusPartialContent || contentType != "multipart/byteranges" {
		l.emit("multi-range-capability", map[string]any{"status": "not-supported-or-unverified", "httpStatus": response.StatusCode, "contentType": contentType, "requestRetried": false})
		return nil
	}
	verified, err := verifyMultiRangeParts(response.Body, response.Header.Get("Content-Type"), ranges, spec.Seed, spec.Size)
	if err != nil {
		return fail(l, "multi-range-integrity-failed", err)
	}
	l.emit("multi-range-capability-passed", map[string]any{"httpStatus": response.StatusCode, "rangeParts": len(ranges), "verifiedBytes": verified, "requestRetried": false})
	return nil
}

func verifyMultiRangeParts(body io.Reader, contentType string, ranges []terabox.BenchByteRange, seed string, totalSize int64) (int64, error) {
	mediaType, params, err := mime.ParseMediaType(contentType)
	if err != nil || mediaType != "multipart/byteranges" || params["boundary"] == "" {
		return 0, errors.New("invalid multi-range response type")
	}
	if len(ranges) < 2 || len(ranges) > 4 || totalSize <= 0 {
		return 0, errors.New("invalid multi-range verification plan")
	}
	expected := make(map[[2]int64]bool, len(ranges))
	var total int64
	for _, item := range ranges {
		if item.Start < 0 || item.Length <= 0 || item.Length > 64*KiB || item.Start > totalSize-item.Length {
			return 0, errors.New("invalid expected byte range")
		}
		key := [2]int64{item.Start, item.Start + item.Length - 1}
		if _, exists := expected[key]; exists {
			return 0, errors.New("duplicate expected byte range")
		}
		expected[key] = false
		total += item.Length
	}
	if total > 128*KiB {
		return 0, errors.New("multi-range verification exceeds byte limit")
	}
	reader := multipart.NewReader(io.LimitReader(body, total+16*KiB), params["boundary"])
	var verified int64
	for {
		part, partErr := reader.NextPart()
		if errors.Is(partErr, io.EOF) {
			break
		}
		if partErr != nil {
			return verified, partErr
		}
		value := part.Header.Get("Content-Range")
		unit, rest, ok := strings.Cut(value, " ")
		if !ok || unit != "bytes" {
			part.Close()
			return verified, errors.New("invalid multi-range content range")
		}
		bounds, size, ok := strings.Cut(rest, "/")
		if !ok || size != strconv.FormatInt(totalSize, 10) {
			part.Close()
			return verified, errors.New("invalid multi-range content range")
		}
		startText, endText, ok := strings.Cut(bounds, "-")
		if !ok {
			part.Close()
			return verified, errors.New("invalid multi-range content range")
		}
		start, e1 := strconv.ParseInt(startText, 10, 64)
		end, e2 := strconv.ParseInt(endText, 10, 64)
		key := [2]int64{start, end}
		already, found := expected[key]
		if e1 != nil || e2 != nil || !found || already {
			part.Close()
			return verified, errors.New("unexpected multi-range part")
		}
		data, readErr := io.ReadAll(io.LimitReader(part, end-start+2))
		part.Close()
		if readErr != nil {
			return verified, readErr
		}
		length := end - start + 1
		if int64(len(data)) != length {
			return verified, errors.New("multi-range part length mismatch")
		}
		want := make([]byte, length)
		fillDeterministic([]byte(seed), start, want)
		if !bytes.Equal(data, want) {
			return verified, errors.New("multi-range deterministic data mismatch")
		}
		expected[key] = true
		verified += length
	}
	for _, seen := range expected {
		if !seen {
			return verified, errors.New("multi-range response omitted a requested part")
		}
	}
	if verified != total {
		return verified, errors.New("multi-range verified byte count mismatch")
	}
	return verified, nil
}

func randomReadTest(l *logger, s *terabox.BenchSession, root string, specs []savedObject, mode string) error {
	cached := make([]fs.Object, len(specs))
	for i, spec := range specs {
		l.set("random-read-setup", spec.Name)
		ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
		obj, err := s.Object(ctx, root+"/"+spec.Name)
		cancel()
		if err != nil {
			return fail(l, "random-read-metadata-failed", err)
		}
		if obj.Size() != spec.Size {
			return fail(l, "random-read-size-mismatch", errors.New("metadata size mismatch"))
		}
		cached[i] = obj
	}
	rng := rand.New(rand.NewSource(517))
	lengths := []int64{4 << 10, 64 << 10, 256 << 10, 1 << 20}
	if mode == "random-read-256k-1m" {
		lengths = lengths[2:]
	}
	for _, length := range lengths {
		stage := fmt.Sprintf("random-read-%dKiB", length>>10)
		if length == MiB {
			stage = "random-read-1MiB"
		}
		latencies := make([]float64, 0, 25)
		start := time.Now()
		for i := 0; i < 25; i++ {
			index := rng.Intn(len(specs))
			spec := specs[index]
			offset := rng.Int63n(spec.Size - length + 1)
			l.set(stage, spec.Name)
			elapsed, err := readVerifiedRange(l, cached[index], spec, offset, length)
			if err != nil {
				l.emit("random-read-failed", map[string]any{"lengthBytes": length, "completed": i, "failures": 1, "failureRate": 1.0 / 25})
				return fail(l, "random-read-failed", err)
			}
			latencies = append(latencies, elapsed)
		}
		duration := time.Since(start)
		l.emit("random-read-size-passed", map[string]any{"lengthBytes": length, "reads": len(latencies), "failures": 0, "failureRate": 0, "latencyMs": distribution(latencies), "ttfbMs": distribution(stageTTFB(l, stage)), "durationMS": duration.Milliseconds(), "throughputBytesPerSecond": float64(length*int64(len(latencies))) / duration.Seconds()})
	}
	if mode == "random-read-256k-1m" {
		return nil
	}
	adjIndex := -1
	for i, o := range specs {
		if o.Size == 128*MiB {
			adjIndex = i
			break
		}
	}
	if adjIndex < 0 {
		return errors.New("no 128 MiB object for adjacent reads")
	}
	adj := specs[adjIndex]
	base := int64(32*MiB) + int64(rng.Intn(1024))*4*KiB
	adjLatencies := make([]float64, 0, 5)
	l.set("adjacent-reads", adj.Name)
	for i := int64(0); i < 5; i++ {
		elapsed, err := readVerifiedRange(l, cached[adjIndex], adj, base+i*4*KiB, 4*KiB)
		if err != nil {
			return fail(l, "adjacent-read-failed", err)
		}
		adjLatencies = append(adjLatencies, elapsed)
	}
	l.emit("adjacent-reads-passed", map[string]any{"requests": 5, "requestedBytes": 20 * KiB, "latencyMs": distribution(adjLatencies), "coalesced": false, "readAhead": false})
	if err := limitedParallelReads(l, cached, specs, rng); err != nil {
		return err
	}
	return nil
}
func readVerifiedRange(l *logger, obj fs.Object, spec savedObject, offset, length int64) (float64, error) {
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	return readVerifiedRangeContext(ctx, obj, spec, offset, length)
}
func readVerifiedRangeContext(ctx context.Context, obj fs.Object, spec savedObject, offset, length int64) (float64, error) {
	started := time.Now()
	body, err := obj.Open(ctx, &fs.RangeOption{Start: offset, End: offset + length - 1})
	if err != nil {
		return 0, err
	}
	data, readErr := io.ReadAll(io.LimitReader(body, length+1))
	_ = body.Close()
	if readErr != nil {
		return 0, readErr
	}
	if int64(len(data)) != length {
		return 0, errors.New("range response length mismatch")
	}
	want := make([]byte, length)
	fillDeterministic([]byte(spec.Seed), offset, want)
	if !bytes.Equal(data, want) {
		return 0, errors.New("deterministic range mismatch")
	}
	return float64(time.Since(started).Microseconds()) / 1000, nil
}
func readVerifiedRangeStreamingContext(ctx context.Context, obj fs.Object, spec savedObject, offset, length int64) (float64, float64, error) {
	if length <= 0 || offset < 0 || offset > spec.Size-length {
		return 0, 0, errors.New("streaming range outside verified object")
	}
	started := time.Now()
	body, err := obj.Open(ctx, &fs.RangeOption{Start: offset, End: offset + length - 1})
	if err != nil {
		return 0, 0, err
	}
	defer body.Close()
	buffer := make([]byte, min64KiB(length))
	var firstChunk float64
	for position := int64(0); position < length; {
		count := int64(len(buffer))
		if count > length-position {
			count = length - position
		}
		chunk := buffer[:int(count)]
		if _, err = io.ReadFull(body, chunk); err != nil {
			return 0, firstChunk, err
		}
		if firstChunk == 0 {
			firstChunk = float64(time.Since(started).Microseconds()) / 1000
		}
		want := make([]byte, count)
		fillDeterministic([]byte(spec.Seed), offset+position, want)
		if !bytes.Equal(chunk, want) {
			return 0, firstChunk, errors.New("streamed deterministic range mismatch")
		}
		position += count
	}
	var extra [1]byte
	n, readErr := body.Read(extra[:])
	if n != 0 {
		return 0, firstChunk, errors.New("streamed range overflow")
	}
	if readErr != io.EOF {
		return 0, firstChunk, errors.New("streamed range did not end cleanly")
	}
	return float64(time.Since(started).Microseconds()) / 1000, firstChunk, nil
}
func min64KiB(length int64) int {
	if length < 64*KiB {
		return int(length)
	}
	return int(64 * KiB)
}

func stageTTFB(l *logger, stage string) []float64 {
	l.mu.Lock()
	defer l.mu.Unlock()
	if stats := l.all[stage]; stats != nil {
		return append([]float64(nil), stats.TTFBMS...)
	}
	return nil
}
func limitedParallelReads(l *logger, cached []fs.Object, specs []savedObject, rng *rand.Rand) error {
	indices := [2]int{-1, -1}
	for i, o := range specs {
		if o.Size == 128*MiB && indices[0] < 0 {
			indices[0] = i
		}
		if o.Size == 256*MiB && indices[1] < 0 {
			indices[1] = i
		}
	}
	if indices[0] < 0 || indices[1] < 0 {
		return errors.New("parallel test requires verified 128 and 256 MiB objects")
	}
	type result struct {
		latency float64
		err     error
	}
	results := make(chan result, 2)
	l.set("limited-parallel-reads", "")
	started := time.Now()
	for j, index := range indices {
		index := index
		offset := int64(40*MiB) + int64(rng.Intn(1024))*KiB
		if j == 1 {
			offset = 80*MiB + int64(rng.Intn(1024))*KiB
		}
		go func() {
			latency, err := readVerifiedRange(l, cached[index], specs[index], offset, 64*KiB)
			results <- result{latency, err}
		}()
	}
	latencies := make([]float64, 0, 2)
	for range 2 {
		r := <-results
		if r.err != nil {
			return fail(l, "parallel-read-failed", r.err)
		}
		latencies = append(latencies, r.latency)
	}
	l.emit("limited-parallel-reads-passed", map[string]any{"concurrency": 2, "requests": 2, "bytes": 128 * KiB, "latencyMs": distribution(latencies), "durationMS": time.Since(started).Milliseconds()})
	return nil
}
func randomRanges(l *logger, s *terabox.BenchSession, root string, objects []savedObject, count int) error {
	l.set("random-ranges", "")
	rng := rand.New(rand.NewSource(517))
	lengths := []int64{4 << 10, 64 << 10, 256 << 10, 1 << 20}
	lat := make([]float64, 0, count)
	startAll := time.Now()
	var total int64
	for i := 0; i < count; i++ {
		o := objects[rng.Intn(len(objects))]
		n := lengths[i%len(lengths)]
		off := rng.Int63n(o.Size - n + 1)
		ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
		obj, e := s.Object(ctx, root+"/"+o.Name)
		if e != nil {
			cancel()
			return fail(l, "range-metadata-failed", e)
		}
		t := time.Now()
		body, e := obj.Open(ctx, &fs.RangeOption{Start: off, End: off + n - 1})
		if e != nil {
			cancel()
			return fail(l, "range-open-failed", e)
		}
		got := make([]byte, n)
		_, e = io.ReadFull(body, got)
		_ = body.Close()
		cancel()
		if e != nil {
			return fail(l, "range-read-failed", e)
		}
		want := make([]byte, n)
		fillDeterministic([]byte(o.Seed), off, want)
		if !bytes.Equal(got, want) {
			l.emit("range-mismatch", map[string]any{"offset": off, "length": n})
			return errors.New("range data mismatch")
		}
		lat = append(lat, float64(time.Since(t).Microseconds())/1000)
		total += n
	}
	sort.Float64s(lat)
	l.emit("range-stage-passed", map[string]any{"reads": count, "bytes": total, "durationMS": time.Since(startAll).Milliseconds(), "latencyP50MS": percentile(lat, .50), "latencyP95MS": percentile(lat, .95), "latencyP99MS": percentile(lat, .99)})
	return nil
}
func sequentialDownloads(l *logger, s *terabox.BenchSession, root string, objects []savedObject) error {
	l.set("sequential-downloads", "")
	start := time.Now()
	var total int64
	for _, o := range objects {
		fileStart := time.Now()
		ctx, cancel := context.WithTimeout(context.Background(), l.transferTimeout(o.Size))
		obj, e := s.Object(ctx, root+"/"+o.Name)
		if e != nil {
			cancel()
			return fail(l, "download-metadata-failed", e)
		}
		if obj.Size() != o.Size {
			cancel()
			return fail(l, "download-size-mismatch", errors.New("metadata size mismatch"))
		}
		body, e := obj.Open(ctx)
		if e != nil {
			cancel()
			return fail(l, "download-open-failed", e)
		}
		h := sha256.New()
		n, e := io.CopyN(h, body, o.Size)
		_ = body.Close()
		cancel()
		if e != nil || n != o.Size || hex.EncodeToString(h.Sum(nil)) != o.SHA256 {
			return fail(l, "sequential-sha256-failed", e)
		}
		l.recordTransfer("download", n, time.Since(fileStart))
		total += n
	}
	elapsed := time.Since(start)
	l.emit("sequential-downloads-passed", map[string]any{"objects": len(objects), "bytes": total, "durationMS": elapsed.Milliseconds(), "bytesPerSecond": float64(total) / elapsed.Seconds()})
	return nil
}
func distribution(values []float64) map[string]float64 {
	if len(values) == 0 {
		return map[string]float64{"min": 0, "average": 0, "max": 0, "p50": 0, "p95": 0, "p99": 0}
	}
	ordered := append([]float64(nil), values...)
	sort.Float64s(ordered)
	sum := 0.0
	for _, v := range ordered {
		sum += v
	}
	return map[string]float64{"min": ordered[0], "average": sum / float64(len(ordered)), "max": ordered[len(ordered)-1], "p50": percentile(ordered, .5), "p95": percentile(ordered, .95), "p99": percentile(ordered, .99)}
}
func summarizeRequestStats(s *stageStats) map[string]any {
	return map[string]any{"requests": s.Requests, "failedRequests": s.Failed, "reusedConnections": s.Reused, "requestBytes": s.RequestBytes, "responseBytes": s.ResponseBytes, "latencyMs": distribution(s.LatencyMS), "ttfbMs": distribution(s.TTFBMS), "bodyDurationMs": distribution(s.BodyMS)}
}
func writeSummary(dir string, l *logger, run string) {
	l.mu.Lock()
	defer l.mu.Unlock()
	result := map[string]any{"runId": run, "stages": map[string]any{}, "routes": map[string]any{}, "temporaryPayloadDiskBytes": 0, "uploadBytesPerSecond": distribution(l.uploadRates), "downloadBytesPerSecond": distribution(l.downloadRates), "uploadedBytes": l.uploadedBytes}
	stages := result["stages"].(map[string]any)
	for name, s := range l.all {
		stages[name] = summarizeRequestStats(s)
	}
	routes := result["routes"].(map[string]any)
	requestCount, failed, reused := 0, 0, 0
	for name, s := range l.routes {
		routes[name] = summarizeRequestStats(s)
		requestCount += s.Requests
		failed += s.Failed
		reused += s.Reused
	}
	result["requestCount"], result["failedRequestCount"] = requestCount, failed
	result["connectionReuseRate"] = float64(reused) / float64(max(1, requestCount))
	if l.uploadedBytes > 0 {
		result["requestsPerUploadedGiB"] = float64(requestCount) / (float64(l.uploadedBytes) / (1 << 30))
	} else {
		result["requestsPerUploadedGiB"] = 0
	}
	var m runtime.MemStats
	runtime.ReadMemStats(&m)
	result["runtimeHeapBytes"], result["runtimeSystemBytes"] = m.HeapAlloc, m.Sys
	b, _ := json.MarshalIndent(result, "", "  ")
	_ = os.WriteFile(filepath.Join(dir, "summary.json"), b, 0600)
}
