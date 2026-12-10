//go:build v1backend

package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/url"
	"strings"
	"time"

	"github.com/rclone/rclone/backend/terabox"
	"github.com/rclone/rclone/backend/terabox/api"
)

const (
	maxWireRequests  = 16
	maxRedirectHops  = 3
	maxResponseBody  = 1 << 20
	maxAggregateBody = 8 << 20
	maxRootPages     = 5
)

func approvedRoute(path string) bool {
	return path == "/" || path == "/api/check/login" || path == "/api/list"
}
func validateRootResponse(path string, body []byte) error {
	if path != "/api/list" {
		return nil
	}
	var response struct {
		Errno *int            `json:"errno"`
		List  json.RawMessage `json:"list"`
	}
	if json.Unmarshal(body, &response) != nil || response.Errno == nil {
		return errors.New("root listing response is malformed")
	}
	if *response.Errno != 0 {
		return nil
	}
	var entries []json.RawMessage
	if json.Unmarshal(response.List, &entries) != nil || entries == nil || len(entries) > 100 {
		return errors.New("root listing is not an array")
	}
	for _, entry := range entries {
		if string(entry) == "null" {
			return errors.New("root listing contained a null entry")
		}
	}
	return nil
}

func (h *helper) verifyLogin(cookie string) loginResult {
	ctx, cancel := context.WithTimeout(context.Background(), 14*time.Second)
	defer cancel()
	client := *h.client
	wire := &loginHTTP{inner: h.client.Transport, cookies: h.cookies, remaining: maxWireRequests}
	client.Transport = wire
	client.CheckRedirect = func(req *http.Request, via []*http.Request) error {
		if len(via) > maxRedirectHops || wire.cookieFor(req.URL) == "" {
			return loginRedirect
		}
		return nil
	}
	if err := terabox.LocalDriveVerifyLogin(ctx, &client, h.origin, cookie, func() string { return wire.loginOrigin }); err != nil {
		var result loginResult
		if !errors.As(err, &result) {
			var apiError api.ErrorInterface
			if !errors.As(err, &apiError) {
				return loginProtocol
			}
			number := apiError.ErrorNumber()
			result = classifyLogin(&number)
		}
		if result == loginRejected && wire.loginOrigin != "" {
			return loginRootRejected
		}
		return result
	}
	if !wire.rootTerminal {
		return loginProtocol
	}
	// Metadata must follow the origin that completed the redirected root check.
	if wire.loginOrigin != "" {
		h.origin = wire.loginOrigin
	}
	return loginOK
}

type loginHTTP struct {
	inner                                      http.RoundTripper
	cookies                                    map[string]map[string]string
	loginOrigin                                string
	remaining, redirects, bodyBytes, rootPages int
	rootTerminal                               bool
}

func (r *loginHTTP) cookieFor(u *url.URL) string {
	path := u.EscapedPath()
	if path == "" {
		path = "/"
	}
	origin := u.Scheme + "://" + u.Host
	if u.User != nil || u.Fragment != "" || !approvedOrigin(origin) || !approvedRoute(path) {
		return ""
	}
	return r.cookies[origin][path]
}

func (r *loginHTTP) RoundTrip(req *http.Request) (*http.Response, error) {
	cookie := r.cookieFor(req.URL)
	if req.Method != http.MethodGet || cookie == "" {
		return nil, loginRedirect
	}
	if r.remaining <= 0 {
		return nil, loginProtocol
	}
	if req.URL.Path == "/api/list" {
		if r.rootPages >= maxRootPages || req.URL.Query().Get("dir") != "/" || req.URL.Query().Get("page") == "" || req.URL.Query().Get("num") != "100" {
			return nil, loginProtocol
		}
		r.rootPages++
	}
	r.remaining--
	req = req.Clone(req.Context())
	req.Header.Set("Cookie", cookie)
	req.Header.Set("User-Agent", providerUserAgent)
	req.Header.Set("Accept-Encoding", "identity")
	req.Header.Set("Referer", req.URL.Scheme+"://"+req.URL.Host)
	req.Header.Del("Authorization")
	req.Header.Del("Proxy-Authorization")
	resp, err := r.inner.RoundTrip(req)
	if err != nil {
		return nil, loginNetwork
	}
	if resp.StatusCode >= 300 && resp.StatusCode < 400 {
		r.redirects++
		if r.redirects > maxRedirectHops || resp.Header.Get("Location") == "" {
			resp.Body.Close()
			return nil, loginRedirect
		}
		destination, err := req.URL.Parse(resp.Header.Get("Location"))
		if err != nil || r.cookieFor(destination) == "" {
			resp.Body.Close()
			return nil, loginRedirect
		}
		return resp, nil
	}
	switch resp.StatusCode {
	case http.StatusOK:
	case http.StatusUnauthorized:
		resp.Body.Close()
		return nil, loginRejected
	case http.StatusForbidden:
		resp.Body.Close()
		return nil, loginForbidden
	case http.StatusTooManyRequests:
		resp.Body.Close()
		return nil, loginThrottled
	default:
		resp.Body.Close()
		return nil, loginProtocol
	}
	if e := resp.Header.Get("Content-Encoding"); e != "" && e != "identity" {
		resp.Body.Close()
		return nil, loginProtocol
	}
	body, err := io.ReadAll(io.LimitReader(resp.Body, maxResponseBody+1))
	resp.Body.Close()
	if err != nil || len(body) > maxResponseBody || r.bodyBytes+len(body) > maxAggregateBody {
		return nil, loginProtocol
	}
	r.bodyBytes += len(body)
	if req.URL.Path == "/api/list" {
		if err := validateRootResponse(req.URL.Path, body); err != nil {
			return nil, loginProtocol
		}
		var response struct {
			Errno int               `json:"errno"`
			List  []json.RawMessage `json:"list"`
		}
		_ = json.Unmarshal(body, &response)
		r.rootTerminal = response.Errno == 0 && len(response.List) < 100
	}
	if req.URL.Path == "/api/check/login" {
		var response struct {
			Errno *int `json:"errno"`
		}
		if json.Unmarshal(body, &response) != nil || response.Errno == nil {
			return nil, loginProtocol
		}
		if *response.Errno == 0 {
			r.loginOrigin = req.URL.Scheme + "://" + req.URL.Host
		}
	}
	if prefix := resp.Header.Get("Url-Domain-Prefix"); prefix != "" {
		labels := strings.Split(req.URL.Host, ".")
		target := *req.URL
		target.Host = prefix + "." + strings.Join(labels[len(labels)-2:], ".")
		if r.cookieFor(&target) == "" {
			resp.Header.Del("Url-Domain-Prefix")
		}
	}
	resp.Body = io.NopCloser(bytes.NewReader(body))
	return resp, nil
}
