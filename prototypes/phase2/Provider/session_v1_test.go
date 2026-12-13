//go:build v1backend

package main

import (
	"context"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

// Run the mounted frame handlers and pinned multipart implementation over real
// HTTP/1.1 TLS sockets. Dial only the local fixture, preserving host pool keys.
func TestMountedPersistentSession(t *testing.T) {
	const run = "0123456789abcdef0123456789abcdef"
	const root = "/LocalDriveV2Research/" + run + "/" + run + "/"
	const part = "/rest/2.0/pcs/superfile2"
	key := func(data string) string { return fmt.Sprintf("%x", sha256.Sum256([]byte(data))) }
	// Original payload, part MD5 and provider-encoded create MD5.
	files := []struct{ data, md5, encoded string }{
		{"abc", "900150983cd24fb0d6963f7d28e17f72", "3df10ad71paa9d7729c23a155f3df292"},
		{"def", "4ed9407630eb1000c0f6b63842defa7d", "31c85567cn728d9943fdbf1a495d7bd7"},
		{"xyz", "d16fb36f0911f878998c136191af705e", "0832bd1f5oc47e80908c35391027de8e"},
	}
	var requests, dials, locates, commits, dirs atomic.Int32
	var corrupt atomic.Bool
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		requests.Add(1)
		i := int(commits.Load())
		q := r.URL.Query()
		switch r.URL.Path {
		case "/api/check/login":
			fmt.Fprint(w, `{"errno":0}`)
		case "/api/list":
			fmt.Fprint(w, `{"errno":0,"list":[]}`)
		case uploadLocatorRoute:
			if r.Host != approvedRegionalDownloadHost || r.Header.Get("Cookie") != "scope=locator" {
				t.Error("locator scope changed")
			}
			switch locates.Add(1) {
			case 1:
				fmt.Fprint(w, `{"errno":0,"host":"kul-cdata.1024terabox.com","expire":90}`)
			case 2:
				fmt.Fprint(w, `{"errno":0,"host":"kul-cdata.1024terabox.com"}`)
			default:
				fmt.Fprint(w, `{"errno":400142}`)
			}
		case "/api/filemetas":
			for _, f := range files[:i] {
				path := root + key(f.data) + "-3"
				if q.Get("target") == fmt.Sprintf("[%q]", path) {
					fmt.Fprintf(w, `{"errno":0,"info":[{"errno":0,"fs_id":42,"path":%q,"size":3,"dlink":"%s/content/%s"}]}`, path, approvedRegionalDownloadOrigin, f.data)
					return
				}
			}
			fmt.Fprint(w, `{"errno":-9}`)
		case "/api/precreate":
			fmt.Fprint(w, `{"errno":0,"uploadid":"fixture"}`)
		case part:
			if r.Header.Get("Cookie") != "scope=part" || "https://"+r.Host != approvedUploadOrigin || i >= len(files) {
				t.Error("unexpected part scope or duplicate upload")
				return
			}
			stream, _, err := r.FormFile("file")
			if err != nil {
				t.Error(err)
				return
			}
			defer stream.Close()
			body, err := io.ReadAll(stream)
			if err != nil || string(body) != files[i].data {
				t.Error("wrong part payload")
			}
			fmt.Fprintf(w, `{"md5":%q}`, files[i].md5)
		case "/api/create":
			if q.Get("isdir") != "0" {
				dirs.Add(1)
				fmt.Fprint(w, `{"errno":0}`)
				return
			}
			if q.Get("rtype") != "0" || i >= len(files) {
				t.Error("unsafe create or duplicate commit")
				return
			}
			commits.Add(1)
			fmt.Fprintf(w, `{"errno":0,"md5":%q,"size":3}`, files[i].encoded)
		case "/content/abc", "/content/def", "/content/xyz":
			http.Redirect(w, r, approvedRegionalDeliveryOrigin+"/bytes/"+strings.TrimPrefix(r.URL.Path, "/content/"), http.StatusFound)
		case "/bytes/abc", "/bytes/def", "/bytes/xyz":
			if r.Header.Get("Cookie") != "scope=delivery" {
				t.Error("redirect leaked source credentials")
			}
			if corrupt.Load() {
				fmt.Fprint(w, "bad")
				return
			}
			fmt.Fprint(w, strings.TrimPrefix(r.URL.Path, "/bytes/"))
		default:
			t.Errorf("unexpected route %s", r.URL.Path)
			http.NotFound(w, r)
		}
	}))
	defer server.Close()
	tr := newProviderTransport()
	defer tr.CloseIdleConnections()
	pool := x509.NewCertPool()
	pool.AddCert(server.Certificate())
	tr.TLSClientConfig = &tls.Config{RootCAs: pool, ServerName: "example.com"}
	tr.DialContext = func(ctx context.Context, network, _ string) (net.Conn, error) {
		dials.Add(1)
		return (&net.Dialer{}).DialContext(ctx, network, server.Listener.Addr().String())
	}
	h := &helper{client: &http.Client{Transport: tr, Timeout: 5 * time.Second}}
	initFrame, err := json.Marshal(initRequest{
		Origin: regionalWebOrigin, RunID: run, VolumeID: run, UploadToken: "fixture-token",
		Cookies: map[string]map[string]string{
			regionalWebOrigin:              {"/api/check/login": "scope=login", "/api/list": "scope=list", "/api/create": "scope=create", "/api/precreate": "scope=start", "/api/filemetas": "scope=meta"},
			approvedRegionalDownloadOrigin: {uploadLocatorRoute: "scope=locator", "/": "scope=download"},
			approvedUploadOrigin:           {part: "scope=part"},
			approvedRegionalDeliveryOrigin: {"/": "scope=delivery"},
		},
	})
	if err != nil {
		t.Fatal(err)
	}
	if reply := h.initialize(initFrame); len(reply) != 1 || reply[0] != 0 {
		t.Fatalf("login failed: %v", reply)
	}
	put := func(data string, verify bool) {
		t.Helper()
		if reply := h.put([]byte(key(data)+data), verify); len(reply) != 1 || reply[0] != 0 {
			t.Fatalf("PUT %q failed: %v %s", data, reply, h.transferTrace)
		}
	}
	read := func(data string) {
		t.Helper()
		if reply := h.read([]byte(key(data) + "\n3\n0\n3")); len(reply) != 12 || string(reply[9:]) != data || reply[0] != 0 {
			t.Fatalf("read %q failed: %v", data, reply)
		}
	}
	put("abc", false)
	first := h.session
	if first == nil || dials.Load() != 4 {
		t.Fatalf("expected one connection per origin, got %d", dials.Load())
	}
	put("def", false)
	put("abc", true)
	for range 5 {
		read("def")
	}
	t.Logf("%d requests, %d TLS connections, locator calls=%d, %d commits", requests.Load(), dials.Load(), locates.Load(), commits.Load())
	if h.session != first || locates.Load() != 1 || commits.Load() != 2 || dirs.Load() != 2 || dials.Load() != 4 {
		t.Fatal("lost backend, locator, directory or socket reuse")
	}
	h.regionalLocatorUntil = time.Now().Add(-time.Second)
	put("xyz", false)
	if locates.Load() != 2 || commits.Load() != 3 || h.session != first {
		t.Fatal("expired locator was reused or backend lost")
	}
	tr.CloseIdleConnections()
	read("abc")
	if h.session != first || dials.Load() <= 4 {
		t.Fatal("socket reconnect must preserve the authenticated backend")
	}
	// The last locator returned a host without a TTL. A new object must
	// locate again, surface the refusal and avoid submitting it.
	if reply := h.put([]byte(key("new")+"new"), false); reply[0] != 13 || locates.Load() != 3 || commits.Load() != 3 || h.session != nil {
		t.Fatal("reused an unleased host or ignored the locator refusal")
	}
	read("def")
	if h.session == nil || h.session == first {
		t.Fatal("the failed write did not drop backend state")
	}
	beforeCorruption := h.session
	corrupt.Store(true)
	charged := h.charged
	if reply := h.read([]byte(key("abc") + "\n3\n0\n3")); len(reply) != 1 || reply[0] != 36 || h.session != nil || h.preparedVolumePath != "" || !h.regionalLocatorUntil.IsZero() || h.charged <= charged {
		t.Fatal("read corruption must invalidate state without refunding the transfer")
	}
	corrupt.Store(false)
	read("abc")
	if h.session == nil || h.session == beforeCorruption || commits.Load() != 3 {
		t.Fatal("recovery failed or replayed a write")
	}
}

func TestObjectTransportRequiresCurrentOperation(t *testing.T) {
	const link = approvedRegionalDownloadOrigin + "/object"
	h := &helper{origin: regionalWebOrigin, client: &http.Client{Transport: readRoundTripper(func(*http.Request) (*http.Response, error) {
		t.Fatal("stale permission reached the network")
		return nil, nil
	})}}
	first := h.newWire()
	if !first.allowDownload(link) {
		t.Fatal("fixture URL refused")
	}
	first.remaining = 0
	next := h.newWire()
	client := h.objectClient()
	for _, ctx := range []context.Context{context.Background(), context.WithValue(context.Background(), operationKey{}, next)} {
		req, _ := http.NewRequestWithContext(ctx, http.MethodGet, link, nil)
		if resp, err := client.Do(req); err == nil {
			resp.Body.Close()
			t.Fatal("accepted unscoped request or stale download URL")
		}
	}
	if next.remaining != 19 || next.denied != 14 {
		t.Fatal("policy or request budget was shared")
	}
}
