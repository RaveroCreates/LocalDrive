//go:build v1backend

package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	libpath "path"
	"regexp"
	"strconv"
	"strings"
	"time"

	"github.com/rclone/rclone/backend/terabox"
)

type backendSession = terabox.LocalDriveSession

// A long-lived REST client must not retain a previous operation's signed URL,
// redirect grants, request budget or trace. Carry those only in the call context.
type operationKey struct{}
type objectTransport struct{}

func (objectTransport) RoundTrip(req *http.Request) (*http.Response, error) {
	wire, ok := req.Context().Value(operationKey{}).(*putHTTP)
	if !ok {
		if req.Body != nil {
			req.Body.Close()
		}
		return nil, errors.New("missing transfer policy")
	}
	return wire.RoundTrip(req)
}

func (h *helper) objectClient() *http.Client {
	client := *h.client
	client.Transport = objectTransport{}
	client.CheckRedirect = func(req *http.Request, via []*http.Request) error {
		wire, ok := req.Context().Value(operationKey{}).(*putHTTP)
		if !ok || len(via) == 0 {
			return http.ErrUseLastResponse
		}
		if len(via) == 1 && req.Method == http.MethodGet && wire.download == req.URL.String() &&
			via[0].URL.Scheme+"://"+via[0].URL.Host == approvedRegionalDownloadOrigin &&
			req.URL.Scheme+"://"+req.URL.Host == approvedRegionalDeliveryOrigin {
			return nil
		}
		if len(via) > 2 || !wire.tokenPage(via[0].URL) || !wire.tokenPage(req.URL) {
			return http.ErrUseLastResponse
		}
		return nil
	}
	return &client
}

func (h *helper) newWire() *putHTTP {
	wire := &putHTTP{
		inner: h.client.Transport, origin: h.origin, cookies: h.cookies[h.origin],
		regionalRootCookie: h.cookies["https://www.1024terabox.com"]["/"],
		downloadCookies: map[string]string{
			approvedDownloadOrigin:         h.cookies[approvedDownloadOrigin]["/"],
			approvedRegionalDownloadOrigin: h.cookies[approvedRegionalDownloadOrigin]["/"],
			approvedRegionalDeliveryOrigin: h.cookies[approvedRegionalDeliveryOrigin]["/"],
		},
		remaining: 20,
	}
	if h.origin == regionalWebOrigin {
		wire.locatorCookie = h.cookies[approvedRegionalDownloadOrigin][uploadLocatorRoute]
	}
	return wire
}

func (h *helper) beginObject(ctx context.Context, wire *putHTTP) (context.Context, error) {
	if h.session == nil {
		session, err := terabox.NewLocalDriveSession(h.objectClient(), h.origin, wire.cookies["/api/filemetas"], h.uploadToken)
		if err != nil {
			return nil, err
		}
		h.session = session
	}
	return context.WithValue(ctx, operationKey{}, wire), nil
}

func (h *helper) finishObject(ctx context.Context, wire *putHTTP, status byte) byte {
	h.transferTrace = summarizeTransfer(wire.trace)
	if wire.denied != 0 {
		status = wire.denied
	}
	if ctx.Err() != nil {
		status = 34
	}
	if status != 0 {
		// Drop backend state, not the helper's transfer accounting. Never replay a PUT.
		h.resetSession()
	} else if !wire.locatorUntil.IsZero() {
		h.regionalLocatorUntil = wire.locatorUntil
	}
	return status
}

func (h *helper) getVerified(path string, size int) ([]byte, byte) {
	ctx, cancel := context.WithTimeout(context.Background(), 25*time.Second)
	defer cancel()
	wire := h.newWire()
	wire.readOnly = true
	ctx, err := h.beginObject(ctx, wire)
	if err != nil {
		return nil, 10
	}
	data, status := h.session.Get(ctx, path, size, wire.allowDownload, wire.takeDownloadDenial, func(note string) { wire.trace = append(wire.trace, note) })
	if status = h.finishObject(ctx, wire, status); status != 0 {
		return nil, status
	}
	return data, 0
}

func (h *helper) putVerified(path string, data []byte, verifyOnly bool) byte {
	ctx, cancel := context.WithTimeout(context.Background(), 25*time.Second)
	defer cancel()
	wire := h.newWire()
	ctx, err := h.beginObject(ctx, wire)
	if err != nil {
		return 10
	}
	var locatorUntil time.Time
	if h.origin == regionalWebOrigin && wire.locatorCookie != "" {
		locatorUntil = h.regionalLocatorUntil
	}
	volumePath := libpath.Dir(path)
	result := h.session.PutVerified(ctx, path, data, verifyOnly, h.preparedVolumePath == volumePath, locatorUntil, func(link string) bool {
		if parsed, err := url.Parse(link); err == nil {
			h.transferHost = parsed.Hostname()
		}
		return wire.allowDownload(link)
	}, func(host string) bool {
		h.transferHost = host
		destination := "https://" + host
		if destination == h.origin {
			return true
		}
		if destination != approvedUploadOrigin {
			return false
		}
		wire.partCookie = h.cookies[destination]["/rest/2.0/pcs/superfile2"]
		if wire.partCookie == "" {
			wire.denied = 24
			return false
		}
		wire.partOrigin = destination
		return true
	}, wire.takeDownloadDenial, func(note string) { wire.trace = append(wire.trace, note) })
	result = h.finishObject(ctx, wire, result)
	if !verifyOnly && result == 0 {
		h.preparedVolumePath = volumePath
	}
	return result
}

func summarizeTransfer(trace []string) string {
	result := strings.Join(trace, "; ")
	if len(result) > 640 {
		return result[len(result)-640:]
	}
	return result
}

type putHTTP struct {
	inner                  http.RoundTripper
	origin, download       string
	partOrigin, partCookie string
	regionalRootCookie     string
	locatorCookie          string
	locatorUntil           time.Time
	signTimestamp          int64
	downloadCookies        map[string]string
	cookies                map[string]string
	remaining              int
	readOnly               bool
	denied                 byte
	trace                  []string
}

func (w *putHTTP) takeDownloadDenial() bool {
	if w.denied != 30 && w.denied != 31 {
		return false
	}
	w.denied = 0
	return true
}

func (w *putHTTP) allowDownload(link string) bool {
	u, err := url.Parse(link)
	if err != nil || u.User != nil || u.Fragment != "" || u.Scheme != "https" ||
		(u.Scheme+"://"+u.Host != w.origin && !approvedDownload(u.Scheme+"://"+u.Host)) {
		return false
	}
	switch u.EscapedPath() {
	case "", "/", "/main", "/api/home/info", "/api/download", "/api/create", "/api/precreate", "/api/filemetas", "/rest/2.0/pcs/file", "/rest/2.0/pcs/superfile2":
		return false
	}
	w.download = u.String()
	return true
}

func safeTokenRoute(u *url.URL) string {
	host := u.Hostname()
	if !validHost(host) || len(host) > 64 {
		host = "[host redacted]"
	}
	path := u.EscapedPath()
	switch path {
	case "":
		path = "/"
	case "/", "/main", "/login", "/home", "/disk", "/api/download", "/api/home/info":
	default:
		path = "/[path redacted]"
	}
	return host + path
}

func (w *putHTTP) tokenPage(u *url.URL) bool {
	path := u.EscapedPath()
	if (path != "" && path != "/") || u.Scheme != "https" || u.User != nil || u.Fragment != "" {
		return false
	}
	origin := u.Scheme + "://" + u.Host
	return origin == w.origin || (w.origin == "https://dm.1024terabox.com" && origin == "https://www.1024terabox.com" && w.regionalRootCookie != "")
}

var regionalPageToken = regexp.MustCompile(`["']?\bbdstoken["']?\s*[:=]\s*["']([A-Za-z0-9]{32})["']`)

func (w *putHTTP) readRegionalPageToken(ctx context.Context) (string, error) {
	page, err := http.NewRequestWithContext(ctx, http.MethodGet, w.origin+"/main", nil)
	if err != nil {
		return "", err
	}
	resp, err := w.RoundTrip(page)
	if err != nil {
		return "", err
	}
	defer resp.Body.Close()
	data, err := io.ReadAll(resp.Body) // RoundTrip has already bounded the response.
	if err != nil {
		return "", errors.New("signed-download page unavailable")
	}
	var token string
	for _, match := range regionalPageToken.FindAllSubmatch(data, -1) {
		value := string(match[1])
		if token != "" && token != value {
			return "", errors.New("ambiguous signed-download page token")
		}
		token = value
	}
	if token == "" {
		return "", errors.New("signed-download page token unavailable")
	}
	return token, nil
}

func regionalLocatorTTL(data []byte) time.Duration {
	var reply struct {
		Errno     *int
		ErrorCode int `json:"error_code"`
		Host      string
		Expire    int64
	}
	if json.Unmarshal(data, &reply) != nil || reply.Errno == nil || *reply.Errno != 0 || reply.ErrorCode != 0 || "https://"+reply.Host != approvedUploadOrigin || reply.Expire <= 0 {
		return 0
	}
	return time.Duration(min(reply.Expire, int64(86400))) * time.Second
}

func (w *putHTTP) RoundTrip(req *http.Request) (*http.Response, error) {
	if w.remaining == 0 {
		w.denied = 26
		return nil, errors.New("transfer request limit")
	}
	w.remaining--
	u := req.URL
	origin := u.Scheme + "://" + u.Host
	isPart := origin == w.partOrigin && req.Method == http.MethodPost && u.EscapedPath() == "/rest/2.0/pcs/superfile2" && u.Query().Get("method") == "upload"
	tokenPage := req.Method == http.MethodGet && w.tokenPage(u)
	download := req.Method == http.MethodGet && w.download != "" && w.download == u.String()
	if u.User != nil || u.Fragment != "" || (origin != w.origin && !isPart && !tokenPage && !download) {
		w.denied = 14
		return nil, errors.New("unapproved transfer origin")
	}
	locator := origin == w.origin && req.Method == http.MethodGet && (req.Body == nil || req.Body == http.NoBody) && u.EscapedPath() == uploadLocatorRoute && u.RawQuery == "method=locateupload"
	regionalLocator := locator && w.origin == regionalWebOrigin
	req = req.Clone(req.Context())
	u = req.URL
	if regionalLocator {
		// Resolve only the pinned locator GET, before selecting its separate credential scope.
		u.Host = approvedRegionalDownloadHost
		req.Host = u.Host
		origin = approvedRegionalDownloadOrigin
	}
	if download {
		req.Header = make(http.Header)
		if cookie := w.downloadCookies[origin]; cookie != "" {
			req.Header.Set("Cookie", cookie)
		}
		req.Header.Set("Referer", w.origin+"/")
	}
	req.Header.Del("Authorization")
	req.Header.Del("Proxy-Authorization")
	req.Header.Set("User-Agent", providerUserAgent)
	req.Header.Set("Accept-Encoding", "identity")
	if !download {
		allowed := false
		switch u.EscapedPath() {
		case "/main":
			allowed = origin == "https://dm.1024terabox.com" && origin == w.origin && req.Method == http.MethodGet && u.RawQuery == ""
		case uploadLocatorRoute:
			allowed = locator
		case "", "/", "/api/filemetas", "/api/home/info", "/api/download":
			allowed = req.Method == http.MethodGet
		case "/api/create", "/api/precreate", "/rest/2.0/pcs/superfile2":
			allowed = req.Method == http.MethodPost
		}
		if !allowed {
			w.denied = 23
			return nil, errors.New("unapproved backend route")
		}
		path := u.EscapedPath()
		if path == "" {
			path = "/"
		}
		cookie := w.cookies[path]
		if regionalLocator {
			cookie = w.locatorCookie
			if cookie == "" {
				w.trace = append(w.trace, "regional locateupload has no browser-scoped cookie")
				return nil, errors.New("no cookie for regional locateupload route")
			}
		} else if isPart {
			cookie = w.partCookie
			req.Header.Del("Referer")
		} else if tokenPage && origin != w.origin {
			cookie = w.regionalRootCookie
			req.Header.Del("Referer")
		}
		if cookie == "" {
			w.denied = 24
			return nil, errors.New("no cookie for backend route")
		}
		req.Header.Set("Cookie", cookie)
		if origin == "https://dm.1024terabox.com" && origin == w.origin && (path == "/api/home/info" || path == "/api/download") {
			// The regional web API signs with its own timestamp and same-origin page token.
			query := req.URL.Query()
			query.Set("web", "1")
			if path == "/api/download" {
				if w.signTimestamp <= 0 {
					return nil, errors.New("signed-download server timestamp unavailable")
				}
				token, err := w.readRegionalPageToken(req.Context())
				if err != nil {
					w.trace = append(w.trace, "same-origin signed-download page token unavailable")
					return nil, err
				}
				query.Set("bdstoken", token)
				query.Set("timestamp", strconv.FormatInt(w.signTimestamp, 10))
			}
			req.URL.RawQuery = query.Encode()
			req.Header.Set("Referer", w.origin+"/main")
		}
	}
	resp, err := w.inner.RoundTrip(req)
	if err != nil {
		w.denied = 25
		if w.readOnly {
			w.denied = readNetworkFailure(err)
			w.trace = append(w.trace, fmt.Sprintf("%s request failure code %d", safeTokenRoute(u), w.denied))
		}
		return nil, errors.New("provider request failed")
	}
	if download || u.Path == "/api/download" || u.Path == "/api/home/info" || (w.readOnly && u.Path == "/api/filemetas") {
		w.trace = append(w.trace, fmt.Sprintf("%s HTTP %d cookie %t", safeTokenRoute(u), resp.StatusCode, req.Header.Get("Cookie") != ""))
		if download && resp.StatusCode == http.StatusOK {
			w.trace = append(w.trace, fmt.Sprintf("delivery declared bytes %d JSON %t", resp.ContentLength, strings.HasPrefix(resp.Header.Get("Content-Type"), "application/json")))
		}
	}
	if locator {
		w.trace = append(w.trace, fmt.Sprintf("locateupload %s HTTP %d scoped-cookie %t", u.Hostname(), resp.StatusCode, req.Header.Get("Cookie") != ""))
	}
	if download && resp.StatusCode == http.StatusFound && origin == approvedRegionalDownloadOrigin {
		if target, err := u.Parse(resp.Header.Get("Location")); err == nil && target.User == nil && target.Fragment == "" &&
			target.Scheme+"://"+target.Host == approvedRegionalDeliveryOrigin && w.allowDownload(target.String()) {
			return resp, nil
		}
	}
	if tokenPage && resp.StatusCode >= 300 && resp.StatusCode < 400 {
		if target, err := u.Parse(resp.Header.Get("Location")); err == nil {
			if len(w.trace) < 3 {
				w.trace = append(w.trace, fmt.Sprintf("%s %d -> %s", safeTokenRoute(u), resp.StatusCode, safeTokenRoute(target)))
			}
			if w.tokenPage(target) {
				return resp, nil
			}
		}
		resp.Body.Close()
		w.denied = 29
		return nil, errors.New("unapproved token redirect")
	}
	encoding := resp.Header.Get("Content-Encoding")
	if resp.StatusCode != http.StatusOK || (encoding != "" && encoding != "identity") {
		resp.Body.Close()
		if download && resp.StatusCode != 403 {
			w.denied = 33
			note := fmt.Sprintf("%s HTTP %d", safeTokenRoute(u), resp.StatusCode)
			if location := resp.Header.Get("Location"); location != "" {
				if target, err := u.Parse(location); err == nil {
					note += " -> " + safeTokenRoute(target)
				}
			}
			w.trace = append(w.trace, note)
		}
		if resp.StatusCode == 403 {
			w.denied = 27
			if download {
				w.denied = 30
				if w.downloadCookies[origin] != "" {
					w.denied = 31
				}
			}
		}
		if resp.StatusCode == 429 {
			w.denied = 28
		}
		if w.readOnly && resp.StatusCode == http.StatusUnauthorized {
			w.denied = 37
		}
		if w.readOnly && resp.StatusCode >= 500 {
			w.denied = 38
		}
		return nil, errors.New("provider response refused")
	}
	if download {
		return resp, nil
	}
	defer resp.Body.Close()
	data, err := io.ReadAll(io.LimitReader(resp.Body, (1<<20)+1))
	if err != nil || len(data) > 1<<20 {
		return nil, errors.New("provider reply exceeds bound")
	}
	if regionalLocator {
		if ttl := regionalLocatorTTL(data); ttl > 0 {
			w.locatorUntil = time.Now().Add(ttl)
		}
	}
	if u.Path == "/api/home/info" {
		var info struct {
			Data struct {
				Sign1     string
				Sign3     string
				Timestamp int64
			}
		}
		if json.Unmarshal(data, &info) != nil || info.Data.Sign1 == "" || info.Data.Sign3 == "" {
			return nil, errors.New("V1 download signing inputs unavailable")
		}
		w.signTimestamp = info.Data.Timestamp
	}
	resp.Header.Del("Url-Domain-Prefix")
	resp.Body = io.NopCloser(bytes.NewReader(data))
	return resp, nil
}
