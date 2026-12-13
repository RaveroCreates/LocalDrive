package main

import (
	"bytes"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
	"time"

	"github.com/rclone/rclone/backend/terabox"
)

func TestTransportOptionsBoundConnectionsAndDistillAltSvc(t *testing.T) {
	for _, options := range []terabox.BenchTransportOptions{{}, {MaxConnsPerHost: 1}, {MaxConnsPerHost: 4, HTTP1Only: true}} {
		if !terabox.BenchTransportOptionsValid(options) {
			t.Fatalf("valid transport options rejected: %+v", options)
		}
	}
	for _, options := range []terabox.BenchTransportOptions{{MaxConnsPerHost: -1}, {MaxConnsPerHost: 5}} {
		if terabox.BenchTransportOptionsValid(options) {
			t.Fatalf("unsafe transport options accepted: %+v", options)
		}
	}
	got := terabox.BenchAltSvcProtocols(`h3=":443"; ma=86400, h2=":443"`)
	if !reflect.DeepEqual(got, []string{"h2", "h3"}) {
		t.Fatalf("Alt-Svc protocols=%v", got)
	}
}

func TestCommandLineSeparatesSessionCheckFromBenchmark(t *testing.T) {
	mode, path, err := parseCommandLine([]string{"--check-only", "auth-check"})
	if err != nil || mode != checkOnlyMode || path != "auth-check" {
		t.Fatalf("check-only args parsed as %v, %q, %v", mode, path, err)
	}
	mode, path, err = parseCommandLine([]string{"benchmark-run"})
	if err != nil || mode != benchmarkMode || path != "benchmark-run" {
		t.Fatalf("benchmark args parsed as %v, %q, %v", mode, path, err)
	}
	for _, args := range [][]string{{}, {"--check-only"}, {"unexpected", "path"}} {
		if _, _, err := parseCommandLine(args); err == nil {
			t.Fatalf("accepted invalid command line %q", args)
		}
	}
}

func TestDeterministicPayloadReaderIsExactlyBoundedAndEOF(t *testing.T) {
	const size = 8193
	seed := []byte("bounded-disposable-test")
	reader := deterministicPayloadReader(seed, size)
	got, err := io.ReadAll(reader)
	if err != nil || int64(len(got)) != size || reader.N != 0 {
		t.Fatalf("read %d bytes, remaining %d, err %v", len(got), reader.N, err)
	}
	var extra [1]byte
	if n, err := reader.Read(extra[:]); n != 0 || err != io.EOF {
		t.Fatalf("after declared size got n=%d err=%v, want EOF", n, err)
	}
	want := make([]byte, size)
	fillDeterministic(seed, 0, want)
	if !bytes.Equal(got, want) {
		t.Fatal("bounded stream differs from deterministic payload")
	}
}

func TestDeterministicRangeMatchesSlice(t *testing.T) {
	seed := []byte("disposable-run/object-7")
	whole := make([]byte, 8193)
	fillDeterministic(seed, 0, whole)
	part := make([]byte, 4097)
	fillDeterministic(seed, 2047, part)
	if !bytes.Equal(part, whole[2047:6144]) {
		t.Fatal("range generation differs from corresponding stream bytes")
	}
	other := make([]byte, len(whole))
	fillDeterministic([]byte("other-object"), 0, other)
	if bytes.Equal(whole, other) {
		t.Fatal("different object seeds produced identical data")
	}
}

func TestUploadBudgetsIncludeBoundedMultipartRetries(t *testing.T) {
	const mib int64 = 1 << 20
	limit, err := terabox.BenchUploadStageWireLimit("single-1MiB", mib, 1)
	if err != nil || limit != 2*(mib+(64<<10)) {
		t.Fatalf("1 MiB wire budget = %d, %v", limit, err)
	}
	if _, err := terabox.BenchUploadStageWireLimit("single-1MiB", 2*mib, 1); err == nil {
		t.Fatal("oversized stage accepted")
	}
	if _, err := terabox.BenchUploadStageWireLimit("unknown-stage", mib, 1); err == nil {
		t.Fatal("unknown stage accepted")
	}
	if !terabox.BenchUploadPartWithinLimit(mib, 0, mib+236, 1) || !terabox.BenchUploadPartWithinLimit(mib, 0, mib+236, 2) {
		t.Fatal("valid part attempt rejected")
	}
	for _, tc := range []struct {
		size    int64
		seq     int
		body    int64
		attempt int
	}{{mib, 0, mib + 236, 3}, {mib, 0, 4*mib + 236, 1}, {mib, 1, mib + 236, 1}} {
		if terabox.BenchUploadPartWithinLimit(tc.size, tc.seq, tc.body, tc.attempt) {
			t.Fatalf("unsafe part accepted: %+v", tc)
		}
	}
}

func TestBenchmarkObjectNameScopeAllowsGeneratedNamesAndRejectsPaths(t *testing.T) {
	for _, name := range []string{"single-1MiB.bin", "eight-128MiB-00.bin", "mixed-128MiB-1.bin"} {
		if !terabox.BenchObjectNameAllowed(name) {
			t.Fatalf("generated benchmark name rejected: %q", name)
		}
	}
	for _, name := range []string{"", "../personal.bin", "sub/file.bin", "name..bin", "unicode-K.bin", "file.BIN"} {
		if terabox.BenchObjectNameAllowed(name) {
			t.Fatalf("unsafe benchmark name accepted: %q", name)
		}
	}
}

func TestBenchTokenValidationMatchesPinnedProviderBoundary(t *testing.T) {
	if !terabox.ValidBenchToken("a!token?") || !terabox.ValidBenchToken(strings.Repeat("x", 2048)) {
		t.Fatal("valid provider token rejected")
	}
	for _, token := range []string{"short", strings.Repeat("x", 2049), "token with space", "token\x7f"} {
		if terabox.ValidBenchToken(token) {
			t.Fatalf("invalid provider token accepted: %q", token)
		}
	}
}

func TestOnlyHTTP200RangeRefusalAllowsOneFreshSignedLink(t *testing.T) {
	if !terabox.BenchCanRefreshSignedRange(http.StatusOK) {
		t.Fatal("HTTP 200 should allow bounded fresh-link retry")
	}
	for _, status := range []int{http.StatusPartialContent, http.StatusFound, http.StatusForbidden} {
		if terabox.BenchCanRefreshSignedRange(status) {
			t.Fatalf("HTTP %d should not refresh signed link", status)
		}
	}
}

func TestDeliveryErrorParserRecognizesOnlyBoundedProviderErrorBodies(t *testing.T) {
	if code, ok := terabox.BenchDeliveryErrorCode([]byte(`{"errno":400141}`)); !ok || code != 400141 {
		t.Fatalf("provider errno parsed as %d, %v", code, ok)
	}
	if _, ok := terabox.BenchDeliveryErrorCode(bytes.Repeat([]byte("x"), 4097)); ok {
		t.Fatal("oversized body parsed as provider error")
	}
	if _, ok := terabox.BenchDeliveryErrorCode([]byte("not-json")); ok {
		t.Fatal("non-JSON body parsed as provider error")
	}
}

func TestRegionalDownloadRedirectIsExactAndPortless(t *testing.T) {
	if !terabox.BenchRegionalDownloadRedirectAllowed("https://dm-d.1024terabox.com/file?sig=source", "https://kul-ddata.1024terabox.com/file?sig=destination") {
		t.Fatal("verified regional delivery hop rejected")
	}
	for _, target := range []string{"https://evil.example/file", "https://kul-ddata.1024terabox.com:443/file", "http://kul-ddata.1024terabox.com/file"} {
		if terabox.BenchRegionalDownloadRedirectAllowed("https://dm-d.1024terabox.com/file", target) {
			t.Fatalf("unapproved regional hop accepted: %q", target)
		}
	}
}

func TestSignedDownloadAllowsOnlyPreviouslyVerifiedProviderOrigin(t *testing.T) {
	if !terabox.BenchSignedDownloadLinkAllowed("https://dm-d.1024terabox.com/file?sign=secret") {
		t.Fatal("verified signed host rejected")
	}
	for _, link := range []string{"https://dm-d.terabox.com/file", "https://evil.example/file", "http://dm-d.1024terabox.com/file", "https://user@dm-d.1024terabox.com/file", "https://dm-d.1024terabox.com:443/file"} {
		if terabox.BenchSignedDownloadLinkAllowed(link) {
			t.Fatalf("unverified signed endpoint accepted: %q", link)
		}
	}
}

func TestRejectedRequestTargetLogsHostnameButNotPathOrQuery(t *testing.T) {
	u, err := url.Parse("https://cdn.terabox.com/private/opaque?sign=secret")
	if err != nil {
		t.Fatal(err)
	}
	if got := terabox.BenchRequestTarget(u); got != "https://cdn.terabox.com" {
		t.Fatalf("request target leaked or lost host: %q", got)
	}
}

func TestConfiguredReadTestsLoadFromBoundedResumePlan(t *testing.T) {
	root := t.TempDir()
	runDir := filepath.Join(root, "run")
	if err := os.Mkdir(runDir, 0700); err != nil {
		t.Fatal(err)
	}
	plan := `{"ReadTests":[{"Name":"random-4m","Mode":"random","RangeBytes":4194304,"Reads":5,"Concurrency":1}]}`
	if err := os.WriteFile(filepath.Join(root, "resume-benchmark.json"), []byte(plan), 0600); err != nil {
		t.Fatal(err)
	}
	got, err := loadConfiguredReadTests(runDir)
	if err != nil || len(got) != 1 || got[0].RangeBytes != 4*MiB || got[0].Reads != 5 {
		t.Fatalf("loaded %v, %v", got, err)
	}
	if err := os.WriteFile(filepath.Join(root, "resume-benchmark.json"), make([]byte, 65<<10), 0600); err != nil {
		t.Fatal(err)
	}
	if _, err = loadConfiguredReadTests(runDir); err == nil {
		t.Fatal("oversized plan accepted")
	}
}

func TestReadTestConfigurationBoundsRangeCountAndConcurrency(t *testing.T) {
	good := []readTestSpec{
		{Name: "random-4m", Mode: "random", RangeBytes: 4 * MiB, Reads: 5, Concurrency: 1},
		{Name: "random-16m", Mode: "random", RangeBytes: 16 * MiB, Reads: 5, Concurrency: 1},
		{Name: "random-32m", Mode: "random", RangeBytes: 32 * MiB, Reads: 2, Concurrency: 1},
		{Name: "reuse-link", Mode: "reuse", RangeBytes: 4 * KiB, Reads: 2, Concurrency: 1, PauseMS: 60000},
		{Name: "adjacent-4m", Mode: "adjacent", RangeBytes: 4 * MiB, Reads: 5, Concurrency: 1},
		{Name: "concurrent-4m-c4", Mode: "concurrent", RangeBytes: 4 * MiB, Reads: 5, Concurrency: 4},
	}
	if err := validateReadTests(good); err != nil {
		t.Fatalf("valid read plan rejected: %v", err)
	}
	bad := append([]readTestSpec(nil), good...)
	bad[0].RangeBytes = 33 * MiB
	if err := validateReadTests(bad); err == nil {
		t.Fatal("range above bounded memory limit accepted")
	}
	bad = append([]readTestSpec(nil), good...)
	bad[0].Reads = 0
	if err := validateReadTests(bad); err == nil {
		t.Fatal("zero read count accepted")
	}
	bad = append([]readTestSpec(nil), good...)
	bad[3].Concurrency = 5
	if err := validateReadTests(bad); err == nil {
		t.Fatal("concurrency above limit accepted")
	}
	bad = append([]readTestSpec(nil), good...)
	bad[2].Concurrency = 2
	if err := validateReadTests(bad); err == nil {
		t.Fatal("concurrent adjacent reads accepted")
	}
}

func TestReadPerformanceReportsMeanAndAggregateThroughputAndRetryRate(t *testing.T) {
	got := summarizeReadPerformance(4*MiB, []float64{1000, 2000}, 2*time.Second, 12, 8, 1, 1)
	if got.AverageThroughputBytesPerSecond != float64(3*MiB) || got.AggregateThroughputBytesPerSecond != float64(4*MiB) || got.P95LatencyMS != 2000 || got.RequestCount != 12 || got.RangeRequestCount != 8 || got.RetryCount != 1 || got.RetryRate != 0.5 {
		t.Fatalf("unexpected metrics: %+v", got)
	}
}

func TestConfiguredReadPlanRequiresValidTestsAndVerifiedObjects(t *testing.T) {
	id := strings.Repeat("a", 32)
	plan := &resumePlan{RunID: id, NextStage: "read-tests", CompletedObjects: []savedObject{
		{Name: "single-128MiB.bin", Size: 128 * MiB, SHA256: strings.Repeat("b", 64), Seed: id + "/single-128MiB/0"},
		{Name: "single-256MiB.bin", Size: 256 * MiB, SHA256: strings.Repeat("c", 64), Seed: id + "/single-256MiB/0"},
	}, ReadTests: []readTestSpec{{Name: "random-4m", Mode: "random", RangeBytes: 4 * MiB, Reads: 5, Concurrency: 1}}}
	if err := validateResumePlan(strings.Repeat("d", 32), plan); err != nil {
		t.Fatalf("valid configured read plan rejected: %v", err)
	}
	plan.ReadTests = nil
	if err := validateResumePlan(strings.Repeat("d", 32), plan); err == nil {
		t.Fatal("configured plan without tests accepted")
	}
}

func TestRandomReadPlanRestrictsObjectsToVerified128And256MiB(t *testing.T) {
	id := strings.Repeat("a", 32)
	plan := &resumePlan{RunID: id, NextStage: "random-read-test", CompletedObjects: []savedObject{
		{Name: "eight-128MiB-00.bin", Size: 128 * MiB, SHA256: strings.Repeat("b", 64), Seed: id + "/eight-128MiB/00"},
		{Name: "eight-256MiB-00.bin", Size: 256 * MiB, SHA256: strings.Repeat("c", 64), Seed: strings.Repeat("d", 32) + "/eight-256MiB/00"},
	}}
	for _, mode := range []string{"random-read-test", "random-read-256k-1m"} {
		plan.NextStage = mode
		if err := validateResumePlan(strings.Repeat("d", 32), plan); err != nil {
			t.Fatalf("valid read-test plan rejected for %s: %v", mode, err)
		}
	}
	if isRandomReadStage("random-read-4k-only") {
		t.Fatal("unexpected random-read mode accepted")
	}
	plan.CompletedObjects[1].Name = "personal.bin"
	if err := validateResumePlan(strings.Repeat("d", 32), plan); err == nil {
		t.Fatal("non-benchmark object accepted")
	}
}

func TestResumePlanAcceptsOnlyVerifiedStagesAndOnePending128MiBObject(t *testing.T) {
	id := strings.Repeat("a", 32)
	plan := &resumePlan{RunID: id, NextStage: "eight-256MiB"}
	for _, mib := range []int{16, 64, 128, 256} {
		stage := fmt.Sprintf("single-%dMiB", mib)
		plan.CompletedObjects = append(plan.CompletedObjects, savedObject{Name: stage + ".bin", Size: int64(mib) * MiB, SHA256: strings.Repeat("a", 64), Seed: id + "/" + stage + "/0"})
	}
	for i := 0; i < 7; i++ {
		name := fmt.Sprintf("eight-128MiB-%02d.bin", i)
		plan.CompletedObjects = append(plan.CompletedObjects, savedObject{Name: name, Size: 128 * MiB, SHA256: strings.Repeat("b", 64), Seed: fmt.Sprintf("%s/eight-128MiB/%02d", id, i)})
	}
	plan.PendingObjects = []savedObject{{Name: "eight-128MiB-07.bin", Size: 128 * MiB, SHA256: strings.Repeat("c", 64), Seed: id + "/eight-128MiB/07"}}
	if err := validateResumePlan(strings.Repeat("d", 32), plan); err != nil {
		t.Fatalf("valid resume plan rejected: %v", err)
	}
	plan.PendingObjects[0].Name = "other.bin"
	if err := validateResumePlan(strings.Repeat("d", 32), plan); err == nil {
		t.Fatal("unexpected pending object accepted")
	}
}

func TestVerifiedOneMiBResumeStartsAtSixteenMiB(t *testing.T) {
	if got := singleStageSizes(false); !reflect.DeepEqual(got, []int64{1, 16, 64, 128, 256}) {
		t.Fatalf("fresh stages = %v", got)
	}
	if got := singleStageSizes(true); !reflect.DeepEqual(got, []int64{16, 64, 128, 256}) {
		t.Fatalf("resumed stages = %v", got)
	}
}

func TestValidatePriorObjectScopesResumeToCommittedOneMiBObject(t *testing.T) {
	good := &priorObject{RunID: strings.Repeat("a", 32), Name: "single-1MiB.bin", Size: MiB, SHA256: strings.Repeat("a", 64)}
	if err := validatePriorObject(strings.Repeat("b", 32), good); err != nil {
		t.Fatalf("valid resume object rejected: %v", err)
	}
	bad := *good
	bad.Name = "personal.bin"
	if err := validatePriorObject(strings.Repeat("b", 32), &bad); err == nil {
		t.Fatal("non-benchmark name accepted")
	}
	bad = *good
	bad.RunID = strings.Repeat("b", 32)
	if err := validatePriorObject(bad.RunID, &bad); err == nil {
		t.Fatal("current run accepted as prior object")
	}
	bad = *good
	bad.SHA256 = "not-a-digest"
	if err := validatePriorObject(strings.Repeat("b", 32), &bad); err == nil {
		t.Fatal("malformed digest accepted")
	}
}

func TestPolicyRouteLabelNeverIncludesArbitraryPath(t *testing.T) {
	if got := terabox.BenchRouteLabel("/rest/2.0/pcs/file"); got != "rest/2.0/pcs/file" {
		t.Fatalf("known route lost: %q", got)
	}
	if got := terabox.BenchRouteLabel("/private/token/value"); got != "other" {
		t.Fatalf("arbitrary route leaked: %q", got)
	}
}

func TestLocatorAllowsOnlyPinnedUploadLookup(t *testing.T) {
	if !terabox.BenchLocatorRouteAllowed("dm-d.1024terabox.com", "GET", "/rest/2.0/pcs/file", "locateupload") {
		t.Fatal("pinned locator request rejected")
	}
	for _, request := range [][4]string{{"kul-ddata.1024terabox.com", "GET", "/rest/2.0/pcs/file", "locateupload"}, {"dm-d.1024terabox.com", "POST", "/rest/2.0/pcs/file", "locateupload"}, {"dm-d.1024terabox.com", "GET", "/rest/2.0/pcs/file", "download"}, {"dm-d.1024terabox.com", "GET", "/rest/2.0/pcs/superfile2", "locateupload"}} {
		if terabox.BenchLocatorRouteAllowed(request[0], request[1], request[2], request[3]) {
			t.Fatalf("unsafe locator route accepted: %v", request)
		}
	}
}

func TestRedirectTargetKeepsExactRouteButRedactsSecrets(t *testing.T) {
	if got := terabox.BenchRedirectTarget("https://dm.1024terabox.com/", "https://dm.1024terabox.com/login?bdstoken=secret&token=secret2"); got != "https://dm.1024terabox.com/login" {
		t.Fatalf("query leaked or route changed: %q", got)
	}
	if got := terabox.BenchRedirectTarget("https://dm.1024terabox.com/", "https://dm.1024terabox.com/login/0123456789abcdef0123456789abcdef"); got != "https://dm.1024terabox.com/login/[redacted]" {
		t.Fatalf("path token leaked: %q", got)
	}
}

func TestRedirectDiagnosticOmitsQueriesAndClassifiesOnlySafeParts(t *testing.T) {
	got := terabox.BenchRedirectClass("https://dm.1024terabox.com/", "https://www.1024terabox.com/disk?token=secret")
	if got != "www.1024terabox.com:disk" {
		t.Fatalf("unexpected sanitized redirect class %q", got)
	}
	if got = terabox.BenchRedirectClass("https://dm.1024terabox.com/", "https://www.1024terabox.com/disk/home/?token=secret"); got != "www.1024terabox.com:disk-home" {
		t.Fatalf("unexpected subpage class %q", got)
	}
	if got = terabox.BenchRedirectClass("https://dm.1024terabox.com/", "https://dm.1024terabox.com/rest/2.0/pcs/file?token=secret"); got != "dm.1024terabox.com:rest" {
		t.Fatalf("unexpected route category %q", got)
	}
	if got = terabox.BenchRedirectClass("https://dm.1024terabox.com/", "https://evil.example/account/path?token=secret"); got != "unapproved-host" {
		t.Fatalf("unsafe host was not redacted: %q", got)
	}
}

func TestHomepageTokenRedirectAllowsOnlyAProviderRoot(t *testing.T) {
	if !terabox.BenchHomepageRedirectAllowed("https://dm.1024terabox.com/", "https://www.1024terabox.com/") {
		t.Fatal("official provider homepage redirect rejected")
	}
	for _, pair := range [][2]string{{"https://dm.1024terabox.com/", "https://dm.1024terabox.com/login"}, {"https://dm.1024terabox.com/", "https://www.1024terabox.com/main"}, {"https://dm.1024terabox.com/", "https://www.1024terabox.com/disk"}, {"https://dm.1024terabox.com/", "https://evil.example/main"}, {"https://dm.1024terabox.com/", "http://www.terabox.com/"}, {"https://dm.1024terabox.com/", "https://www.terabox.com/api/delete"}, {"https://dm.1024terabox.com/api/list", "https://www.terabox.com/"}} {
		if terabox.BenchHomepageRedirectAllowed(pair[0], pair[1]) {
			t.Fatalf("accepted unsafe redirect %q -> %q", pair[0], pair[1])
		}
	}
}

func TestCleanupRootIsRestrictedToGeneratedRunIDs(t *testing.T) {
	const run = "a5049403161b4943a59fca6be66ef459"
	root, err := terabox.BenchRunRoot(run)
	if err != nil || root != "/LocalDriveV2Research/ldv2-bench-"+run {
		t.Fatalf("valid generated root rejected: %q, %v", root, err)
	}
	for _, id := range []string{"", "../personal", "A5049403161B4943A59FCA6BE66EF459", "a5049403161b4943a59fca6be66ef459/child"} {
		if _, err := terabox.BenchRunRoot(id); err == nil {
			t.Fatalf("accepted unsafe run ID %q", id)
		}
	}
}

func TestScopedCookieFallsBackOnlyWhenCallerRequestsIt(t *testing.T) {
	if got := terabox.BenchCookie("scoped=1", "primary=1"); got != "scoped=1" {
		t.Fatalf("scoped cookie lost: %q", got)
	}
	if got := terabox.BenchCookie("", "primary=1"); got != "primary=1" {
		t.Fatalf("pinned backend cookie not reused: %q", got)
	}
	if got := terabox.BenchCookie("", ""); got != "" {
		t.Fatalf("invented a cookie: %q", got)
	}
}

func TestRangeResponseMustExactlyMatchRequestedBytes(t *testing.T) {
	if !terabox.ValidBenchContentRange(206, "bytes 4096-8191/16384", 4096, 4096) {
		t.Fatal("valid exact range rejected")
	}
	for _, tc := range []struct {
		status int
		header string
	}{{200, "bytes 4096-8191/16384"}, {206, "bytes 0-4095/16384"}, {206, "bytes 4096-8190/16384"}, {206, "bytes 4096-8191/*"}} {
		if terabox.ValidBenchContentRange(tc.status, tc.header, 4096, 4096) {
			t.Fatalf("accepted invalid range response: %+v", tc)
		}
	}
}

func TestPercentileAndTimeoutBounds(t *testing.T) {
	if got := percentile([]float64{4, 1, 3, 2}, .95); got != 4 {
		t.Fatalf("p95=%v, want 4", got)
	}
	if got := uploadTimeout(1 << 20); got < minTransferTimeout || got > maxTransferTimeout {
		t.Fatalf("small transfer timeout outside bounds: %v", got)
	}
	if uploadTimeout(256<<20) <= uploadTimeout(1<<20) {
		t.Fatal("timeout does not scale with transfer size")
	}
	if transferTimeout(64<<20, 8*MiBPerSecond) >= transferTimeout(64<<20, 256*KiBPerSecond) {
		t.Fatal("timeout does not adapt to measured throughput")
	}
}
