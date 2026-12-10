//go:build v1backend

package main

import (
	"io"
	"net/http"
	"strings"
	"testing"
)

func TestUploadWireKeepsCredentialsScoped(t *testing.T) {
	const origin = "https://dm.1024terabox.com"
	calls := 0
	wire := &putHTTP{origin: origin, remaining: 8, cookies: map[string]string{"/api/precreate": "ndus=fixture"},
		inner: readRoundTripper(func(req *http.Request) (*http.Response, error) {
			calls++
			cookie := req.Header.Get("Cookie")
			if req.URL.Path == "/object.bin" && cookie != "" {
				t.Fatal("download received credentials")
			}
			if req.URL.Host == "kul-cdata.1024terabox.com" && (cookie != "ndus=part" || req.Header.Get("Referer") != "") {
				t.Fatal("part was not scoped to storage host")
			}
			if req.URL.Path == "/api/precreate" && cookie != "ndus=fixture" {
				t.Fatal("precreate used a different cookie")
			}
			return &http.Response{StatusCode: 200, Header: make(http.Header), Body: io.NopCloser(strings.NewReader("abc"))}, nil
		})}
	for _, target := range []string{"https://foreign.invalid/api/precreate", origin + "/api/filemanager", origin + "/api/create"} {
		req, _ := http.NewRequest(http.MethodPost, target, nil)
		if _, err := wire.RoundTrip(req); err == nil {
			t.Fatalf("admitted unauthorized route %s", target)
		}
	}
	if wire.allowDownload("https://foreign.invalid/object.bin") || calls != 0 {
		t.Fatal("external host reached backend")
	}
	req, _ := http.NewRequest(http.MethodPost, origin+"/api/precreate", nil)
	if _, err := wire.RoundTrip(req); err != nil {
		t.Fatal(err)
	}
	if !wire.allowDownload(origin + "/object.bin") {
		t.Fatal("valid bounded download refused")
	}
	req, _ = http.NewRequest(http.MethodGet, origin+"/object.bin", nil)
	req.Header.Set("Cookie", "ndus=never-forward")
	resp, err := wire.RoundTrip(req)
	if err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
	wire.partOrigin, wire.partCookie = approvedUploadOrigin, "ndus=part"
	req, _ = http.NewRequest(http.MethodPost, approvedUploadOrigin+"/rest/2.0/pcs/superfile2?method=upload", nil)
	req.Header.Set("Cookie", "ndus=base")
	req.Header.Set("Referer", origin)
	resp, err = wire.RoundTrip(req)
	if err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
	if calls != 3 {
		t.Fatal("unexpected provider request count")
	}
}
