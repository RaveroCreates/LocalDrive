//go:build v1backend

package main

import (
	"io"
	"net/http"
	"strings"
	"testing"
)

func TestRegionalSignedDownloadUsesSameOriginBrowserInputs(t *testing.T) {
	const origin = "https://dm.1024terabox.com"
	const token = "0123456789abcdef0123456789abcdef"
	var routes []string
	wire := &putHTTP{origin: origin, remaining: 4, cookies: map[string]string{
		"/main": "ndus=main", "/api/home/info": "ndus=info", "/api/download": "ndus=download",
	}, inner: readRoundTripper(func(req *http.Request) (*http.Response, error) {
		path, q := req.URL.Path, req.URL.Query()
		routes = append(routes, path)
		var body string
		switch path {
		case "/main":
			if req.URL.String() != origin+"/main" || req.Header.Get("Cookie") != "ndus=main" {
				t.Fatal("page credentials were not scoped to /main")
			}
			body = `<script>window.context={"bdstoken":"` + token + `"}</script>`
		case "/api/home/info":
			if q.Get("web") != "1" || req.Header.Get("Cookie") != "ndus=info" {
				t.Fatal("site flags or cookie missing from signing request")
			}
			body = `{"errno":0,"data":{"sign1":"dummy","sign3":"dummy","timestamp":1777777777}}`
		case "/api/download":
			if q.Get("web") != "1" || q.Get("bdstoken") != token || q.Get("timestamp") != "1777777777" || q.Get("fidlist") != "[42]" || req.Header.Get("Cookie") != "ndus=download" {
				t.Fatal("signed request lacks the scoped page token, server timestamp, or exact object ID")
			}
			body = `{"errno":0}`
		default:
			t.Fatal("unexpected provider route")
		}
		return &http.Response{StatusCode: 200, Header: make(http.Header), Body: io.NopCloser(strings.NewReader(body))}, nil
	})}
	for _, path := range []string{"/api/home/info", "/api/download?fidlist=%5B42%5D&timestamp=1"} {
		req, _ := http.NewRequest(http.MethodGet, origin+path, nil)
		resp, err := wire.RoundTrip(req)
		if err != nil {
			t.Fatal(err)
		}
		resp.Body.Close()
	}
	if strings.Join(routes, ",") != "/api/home/info,/main,/api/download" {
		t.Fatal("expected one same-origin token-page request before signed download")
	}
}

func TestRegionalSignedDownloadDoesNotFollowTokenPageRedirect(t *testing.T) {
	const origin = "https://dm.1024terabox.com"
	calls := 0
	wire := &putHTTP{origin: origin, remaining: 3, signTimestamp: 1777777777, cookies: map[string]string{
		"/main": "ndus=main", "/api/download": "ndus=download",
	}, inner: readRoundTripper(func(req *http.Request) (*http.Response, error) {
		calls++
		if req.URL.String() != origin+"/main" {
			t.Fatal("attempted download or followed a redirect without a valid same-origin token")
		}
		return &http.Response{StatusCode: http.StatusFound, Header: http.Header{"Location": []string{"https://foreign.invalid/main"}}, Body: io.NopCloser(strings.NewReader(""))}, nil
	})}
	req, _ := http.NewRequest(http.MethodGet, origin+"/api/download?fidlist=%5B42%5D", nil)
	if _, err := wire.RoundTrip(req); err == nil || calls != 1 {
		t.Fatal("missing token did not stop signed download")
	}
}

func TestReadResolvesFreshSignedLinkAfterProviderDeliveryError(t *testing.T) {
	const origin = "https://dm.1024terabox.com"
	const path = "/LocalDriveV2Research/test/object"
	const payload = "0123456789abcdef0123456789abcdef"
	for _, tc := range []struct {
		name, firstDelivery string
		wantLinks           int
		wantStatus          byte
	}{
		{"typed delivery error", `{"errno":400141}`, 2, 0},
		{"ordinary short payload", "short object", 1, 35},
		{"other provider error", `{"errno":400142}`, 1, 33},
	} {
		t.Run(tc.name, func(t *testing.T) {
			issued := 0
			h := &helper{origin: origin, cookies: map[string]map[string]string{origin: {
				"/api/filemetas": "ndus=meta", "/api/home/info": "ndus=info", "/api/download": "ndus=sign", "/main": "ndus=page",
			}}, client: &http.Client{Transport: readRoundTripper(func(req *http.Request) (*http.Response, error) {
				switch req.URL.Path {
				case "/api/filemetas":
					return response(`{"errno":0,"info":[{"errno":0,"fs_id":42,"path":"` + path + `","size":32,"isdir":0,"dlink":"https://dm-d.terabox.com/initial"}]}`), nil
				case "/initial":
					return &http.Response{StatusCode: 403, Header: make(http.Header), Body: io.NopCloser(strings.NewReader(""))}, nil
				case "/api/home/info":
					return response(`{"errno":0,"data":{"sign1":"abc","sign3":"def","timestamp":1777777777}}`), nil
				case "/main":
					return response(`<script>window.context={"bdstoken":"` + payload + `"}</script>`), nil
				case "/api/download":
					issued++
					link := "/one"
					if issued == 2 {
						link = "/fresh"
					}
					return response(`{"errno":0,"file_info":{"size":32},"dlink":[{"fs_id":"42","dlink":"https://dm-d.1024terabox.com` + link + `"}]}`), nil
				case "/one":
					return response(tc.firstDelivery), nil
				case "/fresh":
					return response(payload), nil
				default:
					t.Fatal("unexpected request")
					return nil, nil
				}
			})}}
			data, status := h.getVerified(path, len(payload))
			if status != tc.wantStatus || issued != tc.wantLinks || (status == 0 && string(data) != payload) || (status != 0 && data != nil) {
				t.Fatalf("status %d, issued %d, returned %d bytes", status, issued, len(data))
			}
		})
	}
}

func TestRegionalLocatorLeaseRequiresExplicitSuccessHostAndTTL(t *testing.T) {
	for _, tc := range []struct {
		body string
		ok   bool
	}{
		{`{"errno":0,"host":"kul-cdata.1024terabox.com","expire":90}`, true},
		{`{"errno":400141,"host":"kul-cdata.1024terabox.com","expire":90}`, false},
		{`{"host":"kul-cdata.1024terabox.com","expire":90}`, false},
		{`{"errno":0,"host":"wrong.invalid","expire":90}`, false},
		{`{"errno":0,"host":"kul-cdata.1024terabox.com","expire":0}`, false},
	} {
		if got := regionalLocatorTTL([]byte(tc.body)); (got > 0) != tc.ok {
			t.Fatalf("unexpected TTL %v for %s", got, tc.body)
		}
	}
}

func TestRegionalUploadLocatorUsesExactBrowserScope(t *testing.T) {
	const origin = "https://dm.1024terabox.com"
	const locator = "/rest/2.0/pcs/file"
	calls := 0
	h := &helper{origin: origin, cookies: map[string]map[string]string{
		origin:                         {locator: "ndus=sign-in"},
		approvedRegionalDownloadOrigin: {"/": "ndus=download", locator: "ndus=locator"},
	}, client: &http.Client{Transport: readRoundTripper(func(req *http.Request) (*http.Response, error) {
		calls++
		if got := req.URL.String(); got != approvedRegionalDownloadOrigin+locator+"?method=locateupload" {
			t.Fatalf("locator went to %s", got)
		}
		if req.Header.Get("Cookie") != "ndus=locator" || req.Header.Get("Authorization") != "" {
			t.Fatal("locator received credentials from the wrong scope")
		}
		return response(`{"errno":0}`), nil
	})}}
	client := &http.Client{Transport: h.newWire()}
	req, _ := http.NewRequest(http.MethodGet, origin+locator+"?method=locateupload", nil)
	req.Header.Set("Cookie", "ndus=never-forward")
	req.Header.Set("Authorization", "fixture")
	resp, err := client.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
	if calls != 1 || req.URL.Hostname() != "dm.1024terabox.com" || req.Header.Get("Cookie") != "ndus=never-forward" {
		t.Fatal("locator did not issue exactly one isolated request")
	}
	for _, target := range []string{approvedRegionalDownloadOrigin + locator + "?method=locateupload", origin + locator + "?method=locateupload&token=fixture"} {
		if bad, err := client.Get(target); err == nil {
			bad.Body.Close()
			t.Fatal("unapproved locator target reached the backend")
		}
	}
	delete(h.cookies[approvedRegionalDownloadOrigin], locator)
	client.Transport = h.newWire()
	if bad, err := client.Get(origin + locator + "?method=locateupload"); err == nil {
		bad.Body.Close()
		t.Fatal("locator without scoped cookies reached the backend")
	}
	if calls != 1 {
		t.Fatal("unexpected provider request count")
	}
}

func TestUploadLocatorRetriesOnlyKnownDenialBeforeSubmission(t *testing.T) {
	const origin = "https://dm.1024terabox.com"
	for _, tc := range []struct {
		first    string
		attempts int
		code     byte
	}{
		{`{"errno":400141}`, 2, 16}, // A second locator succeeds; the precreate fixture stops submission.
		{`{"errno":400142}`, 1, 13},
	} {
		locators, precreates := 0, 0
		h := &helper{origin: origin, uploadToken: "fixture", cookies: map[string]map[string]string{
			origin:                         {"/api/create": "fixture", "/api/filemetas": "fixture", "/api/precreate": "fixture"},
			approvedRegionalDownloadOrigin: {uploadLocatorRoute: "fixture"},
			approvedUploadOrigin:           {"/rest/2.0/pcs/superfile2": "fixture"},
		}, client: &http.Client{Transport: readRoundTripper(func(req *http.Request) (*http.Response, error) {
			switch req.URL.Path {
			case "/api/create":
				return response(`{"errno":0}`), nil
			case "/api/filemetas":
				return response(`{"errno":-9}`), nil
			case uploadLocatorRoute:
				locators++
				if locators == 1 {
					return response(tc.first), nil
				}
				return response(`{"errno":0,"host":"kul-cdata.1024terabox.com"}`), nil
			case "/api/precreate":
				precreates++
				return response(`{"errno":-1}`), nil
			default:
				t.Fatalf("Unexpected request: %s", req.URL.Path)
				return nil, nil
			}
		})}}
		status := h.putVerified("/LocalDriveV2Research/run/vol/object", []byte("abc"), false)
		if status != tc.code || locators != tc.attempts || precreates != tc.attempts-1 {
			t.Fatalf("locator status %d, attempts %d, precreate %d", status, locators, precreates)
		}
	}
}

func TestPreparedVolumeSkipsOnlyItsDirectoryCreates(t *testing.T) {
	const origin = "https://dm.1024terabox.com"
	for _, tc := range []struct {
		prepared string
		want     int
	}{{"", 2}, {"/LocalDriveV2Research/run/vol", 0}, {"/LocalDriveV2Research/run/other", 2}} {
		creates, metas := 0, 0
		h := &helper{origin: origin, preparedVolumePath: tc.prepared, cookies: map[string]map[string]string{origin: {"/api/create": "fixture", "/api/filemetas": "fixture"}}, client: &http.Client{Transport: readRoundTripper(func(req *http.Request) (*http.Response, error) {
			switch req.URL.Path {
			case "/api/create":
				creates++
				return response(`{"errno":0}`), nil
			case "/api/filemetas":
				metas++
				return response(`{"errno":-6}`), nil
			default:
				t.Fatalf("unexpected path %s", req.URL.Path)
				return nil, nil
			}
		})}}
		if status := h.putVerified("/LocalDriveV2Research/run/vol/object", make([]byte, 262144), false); status != 12 || creates != tc.want || metas != 1 || h.preparedVolumePath != "" {
			t.Fatalf("status %d mkdir %d metas %d prepared %q", status, creates, metas, h.preparedVolumePath)
		}
	}
}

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
