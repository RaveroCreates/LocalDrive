package main

import (
	"crypto/sha256"
	"encoding/hex"
	"io"
	"net/http"
	"strings"
	"testing"
)

type readRoundTripper func(*http.Request) (*http.Response, error)

func (f readRoundTripper) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

func TestDisposableFixtureOnlyReadsItsExactPath(t *testing.T) {
	const origin = "https://www.terabox.com"
	const hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
	const run = "0123456789abcdef0123456789abcdef"
	path := "/LocalDriveV2Research/" + run + "-" + hash + "-3"
	calls := 0
	h := &helper{initialized: true, disposableFixture: true, origin: origin, run: run,
		cookies: map[string]map[string]string{origin: {"/api/filemetas": "ndus=metadata"}},
		client: &http.Client{Transport: readRoundTripper(func(req *http.Request) (*http.Response, error) {
			calls++
			if req.URL.Path == "/api/filemetas" {
				if req.URL.Query().Get("target") != `["`+path+`"]` {
					t.Fatal("fixture metadata request escaped its exact key")
				}
				return response(`{"errno":0,"info":[{"path":"` + path + `","size":3,"isdir":0,"dlink":"` + origin + `/download/fixture"}]}`), nil
			}
			if req.URL.Path != "/download/fixture" || req.Header.Get("Cookie") != "" {
				t.Fatal("unexpected download destination or browser credentials")
			}
			return &http.Response{StatusCode: 206, Header: http.Header{"Content-Range": {"bytes 0-2/3"}}, ContentLength: 3, Body: io.NopCloser(strings.NewReader("abc")), Request: req}, nil
		})}}
	if got := h.read([]byte(strings.Repeat("0", 64) + "\n3\n0\n3")); len(got) != 1 || got[0] == 0 || calls != 0 {
		t.Fatal("fixture mode admitted another object")
	}
	if got := h.read([]byte(hash + "\n3\n0\n3")); len(got) != 12 || got[0] != 0 || string(got[9:]) != "abc" || calls != 2 {
		t.Fatalf("fixture did not return exact bytes: calls=%d", calls)
	}
	if got := h.read([]byte(hash + "\n3\n0\n3")); len(got) != 1 || got[0] == 0 || calls != 2 {
		t.Fatal("fixture read was retried")
	}
}

func TestReadExactObjectAndByteSlice(t *testing.T) {
	body := []byte("abc")
	sum := sha256.Sum256(body)
	hash := hex.EncodeToString(sum[:])
	origin := "https://www.terabox.com"
	link := origin + "/download/fixture"
	calls := 0
	h := &helper{initialized: true, origin: origin, run: "run", volume: "volume", charged: 0,
		cookies: map[string]map[string]string{origin: {"/api/filemetas": "ndus=metadata"}},
		client: &http.Client{Transport: readRoundTripper(func(req *http.Request) (*http.Response, error) {
			calls++
			if req.URL.Path == "/api/filemetas" {
				if req.Header.Get("Cookie") != "ndus=metadata" {
					t.Fatal("metadata cookie missing")
				}
				return response(`{"errno":0,"info":[{"path":"/LocalDriveV2Research/run/volume/` + hash + `-3","size":3,"isdir":0,"dlink":"` + link + `"}]}`), nil
			}
			if req.Header.Get("Cookie") != "" {
				t.Fatal("download received credential-bearing cookie")
			}
			if req.Header.Get("Range") != "bytes=0-2" {
				t.Fatalf("range = %q", req.Header.Get("Range"))
			}
			return &http.Response{StatusCode: http.StatusPartialContent, Header: http.Header{
				"Content-Range": []string{"bytes 0-2/3"}, "Content-Length": []string{"3"}}, ContentLength: 3, Body: io.NopCloser(strings.NewReader("abc")), Request: req}, nil
		})}}
	got := h.read([]byte(hash + "\n3\n1\n1"))
	if len(got) != 10 || got[0] != 0 || got[9] != 'b' {
		t.Fatalf("slice response = %v", got)
	}
	if calls != 2 {
		t.Fatalf("calls = %d", calls)
	}
}

func TestUnapprovedDownloadReportsOnlyValidatedHostname(t *testing.T) {
	const origin = "https://dm.1024terabox.com"
	const host = "dm-d.1024terabox.com"
	const hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
	path := "/LocalDriveV2Research/run/volume/" + hash + "-3"
	calls := 0
	h := &helper{initialized: true, origin: origin, run: "run", volume: "volume",
		cookies: map[string]map[string]string{origin: {"/api/filemetas": "ndus=metadata"}},
		client: &http.Client{Transport: readRoundTripper(func(req *http.Request) (*http.Response, error) {
			calls++
			if req.URL.Path != "/api/filemetas" {
				t.Fatal("rejected download host was contacted")
			}
			return response(`{"errno":0,"info":[{"path":"` + path + `","size":3,"isdir":0,"dlink":"https://` + host + `/private/path?token=never-return-this"}]}`), nil
		})}}
	got := h.read([]byte(hash + "\n3\n0\n3"))
	if string(got) != "\x02host "+host || calls != 1 {
		t.Fatalf("rejection trace = %q, metadata calls = %d", got, calls)
	}
}

func TestReadRejectsUnsafeResponsesWithoutBytes(t *testing.T) {
	body := []byte("abc")
	sum := sha256.Sum256(body)
	hash := hex.EncodeToString(sum[:])
	origin := "https://www.terabox.com"
	cases := []struct {
		name, metadata, contentRange, download string
		status                                 int
	}{
		{name: "wrong path", metadata: `{"errno":0,"info":[{"path":"/wrong","size":3,"isdir":0,"dlink":"` + origin + `/d"}]}`, status: 206, contentRange: "bytes 0-2/3", download: "abc"},
		{name: "unapproved download origin", metadata: `{"errno":0,"info":[{"path":"/LocalDriveV2Research/run/volume/` + hash + `-3","size":3,"isdir":0,"dlink":"https://cdn.invalid/d"}]}`, status: 206, contentRange: "bytes 0-2/3", download: "abc"},
		{name: "200", metadata: `{"errno":0,"info":[{"path":"/LocalDriveV2Research/run/volume/` + hash + `-3","size":3,"isdir":0,"dlink":"` + origin + `/d"}]}`, status: 200, contentRange: "", download: "abc"},
		{name: "wrong range", metadata: `{"errno":0,"info":[{"path":"/LocalDriveV2Research/run/volume/` + hash + `-3","size":3,"isdir":0,"dlink":"` + origin + `/d"}]}`, status: 206, contentRange: "bytes 1-3/3", download: "abc"},
		{name: "short", metadata: `{"errno":0,"info":[{"path":"/LocalDriveV2Research/run/volume/` + hash + `-3","size":3,"isdir":0,"dlink":"` + origin + `/d"}]}`, status: 206, contentRange: "bytes 0-2/3", download: "ab"},
		{name: "overlong", metadata: `{"errno":0,"info":[{"path":"/LocalDriveV2Research/run/volume/` + hash + `-3","size":3,"isdir":0,"dlink":"` + origin + `/d"}]}`, status: 206, contentRange: "bytes 0-2/3", download: "abcd"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			h := &helper{initialized: true, origin: origin, run: "run", volume: "volume", cookies: map[string]map[string]string{origin: {"/api/filemetas": "ndus=x"}}, client: &http.Client{Transport: readRoundTripper(func(req *http.Request) (*http.Response, error) {
				if req.URL.Path == "/api/filemetas" {
					return response(tc.metadata), nil
				}
				return &http.Response{StatusCode: tc.status, Header: http.Header{"Content-Range": []string{tc.contentRange}}, Body: io.NopCloser(strings.NewReader(tc.download)), Request: req}, nil
			})}}
			got := h.read([]byte(hash + "\n3\n0\n3"))
			if len(got) != 1 || got[0] == 0 {
				t.Fatalf("unsafe response returned %v", got)
			}
		})
	}
}

func response(body string) *http.Response {
	return &http.Response{StatusCode: 200, Header: http.Header{"Content-Type": []string{"application/json"}}, Body: io.NopCloser(strings.NewReader(body))}
}
