//go:build v1backend

package main

import (
	"encoding/json"
	"io"
	"net/http"
	"strings"
	"testing"
)

func TestPinnedVerificationUsesActiveDMHost(t *testing.T) {
	const host = "https://dm.1024terabox.com"
	calls := 0
	h := &helper{client: &http.Client{Transport: loginRoundTripper(func(req *http.Request) (*http.Response, error) {
		calls++
		if req.URL.Scheme+"://"+req.URL.Host != host {
			t.Fatal("left the signed-in browser origin")
		}
		body := `{"errno":0}`
		if req.URL.Path == "/api/check/login" {
			if req.Header.Get("Cookie") != "ndus=dm-login" {
				t.Fatal("wrong login cookie")
			}
		} else {
			if req.URL.Path != "/api/list" || req.Header.Get("Cookie") != "ndus=dm-root" {
				t.Fatal("wrong root route or cookie")
			}
			body = `{"errno":0,"list":[]}`
		}
		return &http.Response{StatusCode: 200, Header: http.Header{}, Body: io.NopCloser(strings.NewReader(body)), Request: req}, nil
	})}}
	payload, _ := json.Marshal(initRequest{RunID: "run", VolumeID: "volume", Origin: host,
		Cookies: map[string]map[string]string{host: {"/api/check/login": "ndus=dm-login", "/api/list": "ndus=dm-root"}}})
	if got := h.initialize(payload); loginResult(got[0]) != loginOK || calls != 2 || !h.initialized {
		t.Fatalf("active browser origin could not verify sign-in and root: result %v, requests %d", got, calls)
	}
}

func TestPinnedVerificationFlow(t *testing.T) {
	const first = "https://www.terabox.com"
	const regional = "https://www.1024terabox.com"
	for _, scenario := range []struct {
		name, redirect, root string
		regionalCookie       bool
		want                 loginResult
		calls                int
	}{
		{"regional", regional, `{"errno":0,"list":[]}`, true, loginOK, 3},
		{"no-matching-cookie", regional, "", false, loginRedirect, 1},
		{"foreign", "https://foreign.invalid", "", true, loginRedirect, 1},
		{"root-failed", regional, `{"errno":-6,"list":[]}`, true, loginRootRejected, 3},
		{"root-malformed", regional, `{"errno":0,"list":null}`, true, loginProtocol, 3},
	} {
		t.Run(scenario.name, func(t *testing.T) {
			calls := 0
			h := &helper{client: &http.Client{Transport: loginRoundTripper(func(req *http.Request) (*http.Response, error) {
				calls++
				origin := req.URL.Scheme + "://" + req.URL.Host
				body := `{"errno":0}`
				status := 200
				headers := make(http.Header)
				if calls == 1 {
					if origin != first || req.URL.Path != "/api/check/login" || req.Header.Get("Cookie") != "ndus=first" {
						t.Fatal("unexpected initial sign-in request")
					}
					status = 302
					headers.Set("Location", scenario.redirect+"/api/check/login")
				} else if req.URL.Path == "/api/check/login" {
					if origin != regional || req.Header.Get("Cookie") != "ndus=regional" {
						t.Fatal("wrong redirected credential")
					}
				} else {
					if req.URL.Path != "/api/list" || req.URL.Query().Get("dir") != "/" || origin != regional || req.Header.Get("Cookie") != "ndus=regional-root" {
						t.Fatal("wrong root check scope")
					}
					body = scenario.root
				}
				return &http.Response{StatusCode: status, Header: headers, Body: io.NopCloser(strings.NewReader(body)), Request: req}, nil
			})}}
			cookies := map[string]map[string]string{first: {"/api/check/login": "ndus=first"}}
			if scenario.regionalCookie {
				cookies[regional] = map[string]string{"/api/check/login": "ndus=regional", "/api/list": "ndus=regional-root"}
			}
			payload, _ := json.Marshal(initRequest{RunID: "run", VolumeID: "volume", Origin: first, Cookies: cookies})
			if got := h.initialize(payload); loginResult(got[0]) != scenario.want || calls != scenario.calls || h.initialized != (scenario.want == loginOK) {
				t.Errorf("result %v, requests %d; want %v and %d requests", got, calls, scenario.want, scenario.calls)
			}
			if scenario.want == loginOK && h.origin != regional {
				t.Fatalf("metadata origin was not retained after redirected root check: %q", h.origin)
			}
		})
	}
}
