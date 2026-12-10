package main

import (
	"encoding/json"
	"io"
	"net/http"
	"strings"
	"testing"
)

func TestLoginClassification(t *testing.T) {
	for _, tc := range []struct {
		errno int
		want  loginResult
	}{
		{0, loginOK}, {-6, loginRejected}, {4000023, loginChallenge},
		{450016, loginChallenge}, {12345, loginProtocol},
	} {
		if got := classifyLogin(&tc.errno); got != tc.want {
			t.Errorf("errno %d: got %d, want %d", tc.errno, got, tc.want)
		}
	}
	if got := classifyLogin(nil); got != loginProtocol {
		t.Errorf("missing errno: got %d, want %d", got, loginProtocol)
	}
}

type loginRoundTripper func(*http.Request) (*http.Response, error)

func (f loginRoundTripper) RoundTrip(req *http.Request) (*http.Response, error) { return f(req) }

func TestInitializeReportsProviderResult(t *testing.T) {
	const host = "https://www.1024terabox.com"
	const fixtureCookie = "ndus=fixture; companion=fixture"
	for _, tc := range []struct {
		status int
		body   string
		want   loginResult
	}{
		{200, `{"errno":0}`, loginOK}, {200, `{"errno":-6}`, loginRejected},
		{200, `{}`, loginProtocol}, {200, `<html>`, loginProtocol},
		{302, ``, loginRedirect}, {403, ``, loginForbidden}, {429, ``, loginThrottled},
	} {
		var paths []string
		h := &helper{client: &http.Client{Transport: loginRoundTripper(func(req *http.Request) (*http.Response, error) {
			paths = append(paths, req.URL.Path)
			if req.URL.Scheme != "https" || req.URL.Host != "www.1024terabox.com" || req.Header.Get("Cookie") != fixtureCookie || req.Header.Get("User-Agent") != providerUserAgent {
				t.Fatal("unexpected sign-in request scope or cookie handoff")
			}
			if tc.status == 200 && tc.want == loginOK && req.URL.Path != "/api/check/login" {
				return &http.Response{StatusCode: 200, Header: http.Header{}, Body: io.NopCloser(strings.NewReader(`{"errno":0,"list":[]}`)), Request: req}, nil
			}
			if req.URL.Path != "/api/check/login" {
				t.Fatal("unexpected root request")
			}
			return &http.Response{StatusCode: tc.status, Header: http.Header{}, Body: io.NopCloser(strings.NewReader(tc.body)), Request: req}, nil
		})}}
		payload, _ := json.Marshal(initRequest{RunID: "run", VolumeID: "volume", Origin: host,
			Cookies: map[string]map[string]string{host: {"/api/check/login": fixtureCookie, "/api/list": fixtureCookie}}})
		got := h.initialize(payload)
		if len(got) != 1 || loginResult(got[0]) != tc.want || h.initialized != (tc.want == loginOK) {
			t.Errorf("HTTP %d, paths %v: got %v, want %d", tc.status, paths, got, tc.want)
		}
	}
}
