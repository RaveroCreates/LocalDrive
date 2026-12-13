package main

import (
	"bufio"
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"os"
	"strconv"
	"strings"
	"time"
)

const maxObject = 16 * 1024 * 1024
const maxControl = 64 * 1024
const maxUpload = 256 * 1024
const approvedUploadOrigin = "https://kul-cdata.1024terabox.com"
const approvedDownloadOrigin = "https://dm-d.terabox.com"
const approvedRegionalDownloadHost = "dm-d.1024terabox.com"
const approvedRegionalDownloadOrigin = "https://" + approvedRegionalDownloadHost
const approvedRegionalDeliveryOrigin = "https://kul-ddata.1024terabox.com"
const regionalWebOrigin = "https://dm.1024terabox.com"
const uploadLocatorRoute = "/rest/2.0/pcs/file"

func approvedDownload(origin string) bool {
	return origin == approvedDownloadOrigin || origin == approvedRegionalDownloadOrigin || origin == approvedRegionalDeliveryOrigin
}

const protocolVersion = 2
const magic = 0x3156424c
const maxTransfer = 512 * 1024 * 1024
const disposableHash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"

var errUnapprovedDownload = errors.New("unapproved download destination")

type unapprovedDownloadError struct{ host string }

func (e *unapprovedDownloadError) Error() string        { return errUnapprovedDownload.Error() }
func (e *unapprovedDownloadError) Is(target error) bool { return target == errUnapprovedDownload }

const providerUserAgent = "terabox;1.42.2.150;PC;PC-Windows;10.0.22631;WindowsTeraBox"

type loginResult byte

const (
	loginOK loginResult = iota
	loginInvalid
	loginNetwork
	loginRejected
	loginForbidden
	loginThrottled
	loginChallenge
	loginProtocol
	loginRedirect
	loginRootRejected
)

func (loginResult) Error() string { return "provider request failed" }

func classifyLogin(errno *int) loginResult {
	if errno == nil {
		return loginProtocol
	}
	switch *errno {
	case 0:
		return loginOK
	case -6:
		return loginRejected
	case 4000023, 450016:
		return loginChallenge
	default:
		return loginProtocol
	}
}

func main() {
	if err := run(); err != nil && !errors.Is(err, io.EOF) {
		os.Exit(1)
	}
}

type helper struct {
	in                   *bufio.Reader
	out                  *os.File
	client               *http.Client
	origin, run, volume  string
	cookies              map[string]map[string]string
	charged              int64
	initialized          bool
	disposableFixture    bool
	transferHost         string
	transferTrace        string
	uploadToken          string
	session              *backendSession // One per authenticated helper. The pipe dispatches frames serially.
	preparedVolumePath   string          // One verified disposable directory in this authenticated helper only.
	regionalLocatorUntil time.Time       // In-memory only; helper initialization is single-session.
}

func newProviderTransport() *http.Transport {
	transport := http.DefaultTransport.(*http.Transport).Clone()
	transport.Proxy = nil
	transport.DisableCompression = true
	transport.MaxResponseHeaderBytes = 64 * 1024
	transport.ResponseHeaderTimeout = 10 * time.Second
	// Match the benchmark pool, keeping the mounted helper's tighter deadlines.
	transport.MaxIdleConns = 8
	transport.MaxIdleConnsPerHost = 2
	transport.MaxConnsPerHost = 2
	transport.IdleConnTimeout = 90 * time.Second
	transport.DialContext = (&net.Dialer{Timeout: 15 * time.Second, KeepAlive: 30 * time.Second}).DialContext
	return transport
}

func (h *helper) resetSession() {
	h.session = nil
	h.preparedVolumePath = ""
	h.regionalLocatorUntil = time.Time{}
}

func run() error {
	transport := newProviderTransport()
	defer transport.CloseIdleConnections()
	h := &helper{in: bufio.NewReader(os.Stdin), out: os.Stdout, client: &http.Client{
		Transport: transport, Timeout: 15 * time.Second,
		CheckRedirect: func(_ *http.Request, _ []*http.Request) error { return http.ErrUseLastResponse },
	}}
	for {
		typ, id, payload, err := readFrame(h.in)
		if err != nil {
			return err
		}
		var reply []byte
		switch typ {
		case 1:
			reply = h.initialize(payload)
		case 2:
			reply = h.read(payload)
		case 3:
			reply = h.put(payload, false)
		case 5:
			reply = h.put(payload, true)
		case 4:
			reply = []byte{1}
		default:
			reply = []byte{1}
		}
		if err := writeFrame(h.out, typ, id, reply); err != nil {
			return err
		}
	}
}

type initRequest struct {
	RunID             string                       `json:"runId"`
	VolumeID          string                       `json:"volumeId"`
	Origin            string                       `json:"origin"`
	Cookies           map[string]map[string]string `json:"cookies"`
	DisposableFixture bool                         `json:"disposableFixture"`
	UploadToken       string                       `json:"uploadToken"`
}

func approvedOrigin(origin string) bool {
	switch origin {
	case "https://www.terabox.com", "https://terabox.com", "https://www.1024terabox.com", "https://1024terabox.com", "https://dm.1024terabox.com":
		return true
	}
	return false
}

func (h *helper) initialize(p []byte) []byte {
	var init initRequest
	if h.initialized || len(p) > maxControl || json.Unmarshal(p, &init) != nil || !safePart(init.RunID) ||
		!safePart(init.VolumeID) || !approvedOrigin(init.Origin) || len(init.Cookies) > 9 {
		return []byte{byte(loginInvalid)}
	}
	for origin, routes := range init.Cookies {
		if !approvedOrigin(origin) && origin != approvedUploadOrigin && !approvedDownload(origin) {
			return []byte{byte(loginInvalid)}
		}
		for path, cookie := range routes {
			regionalLocator := init.Origin == regionalWebOrigin && origin == approvedRegionalDownloadOrigin && path == uploadLocatorRoute
			if (origin == approvedUploadOrigin && path != "/rest/2.0/pcs/superfile2") || (approvedDownload(origin) && path != "/" && !regionalLocator) {
				return []byte{byte(loginInvalid)}
			}
			switch path {
			case "/main":
				if origin != "https://dm.1024terabox.com" {
					return []byte{byte(loginInvalid)}
				}
			case "/", "/api/check/login", "/api/list", "/api/filemetas", "/api/create", "/api/precreate", "/rest/2.0/pcs/file", "/rest/2.0/pcs/superfile2", "/api/home/info", "/api/download":
			default:
				return []byte{byte(loginInvalid)}
			}
			if len(cookie) == 0 || len(cookie) > 8*1024 || strings.ContainsAny(cookie, "\r\n\x00") {
				return []byte{byte(loginInvalid)}
			}
		}
	}
	cookie := init.Cookies[init.Origin]["/api/check/login"]
	if cookie == "" {
		return []byte{byte(loginInvalid)}
	}
	h.origin, h.cookies = init.Origin, init.Cookies
	if result := h.verifyLogin(cookie); result != loginOK {
		h.cookies = nil
		return []byte{byte(result)}
	}
	if init.UploadToken != "" && init.Origin == h.origin && validUploadToken(init.UploadToken) {
		h.uploadToken = init.UploadToken
	}
	h.run, h.volume = init.RunID, init.VolumeID
	h.disposableFixture = init.DisposableFixture
	h.initialized = true
	return []byte{byte(loginOK)}
}

func (h *helper) put(p []byte, verifyOnly bool) []byte {
	if !h.initialized || h.disposableFixture || !hexID(h.run) || !hexID(h.volume) || len(p) <= 64 || len(p) > 64+maxUpload {
		return []byte{1}
	}
	digest := sha256.Sum256(p[64:])
	charge := int64(len(p) - 63)
	if !verifyOnly {
		charge *= 2
	} // One binary upload plus verified readback.
	if hex.EncodeToString(digest[:]) != string(p[:64]) || charge > maxTransfer-h.charged {
		return []byte{1}
	}
	h.charged += charge
	path := "/LocalDriveV2Research/" + h.run + "/" + h.volume + "/" + string(p[:64]) + "-" + strconv.Itoa(len(p)-64)
	h.transferHost, h.transferTrace = "", ""
	code := h.putVerified(path, p[64:], verifyOnly)
	if (code == 13 || code == 21 || code >= 29) && h.transferTrace != "" {
		return append([]byte{code}, h.transferTrace...)
	}
	if (code == 14 || code == 22) && validHost(h.transferHost) {
		return append([]byte{code}, h.transferHost...)
	}
	return []byte{code}
}

func validUploadToken(token string) bool {
	if len(token) < 8 || len(token) > 2048 {
		return false
	}
	for _, c := range token {
		if c < 33 || c > 126 {
			return false
		}
	}
	return true
}

func validHost(host string) bool {
	if len(host) > 253 || !strings.Contains(host, ".") {
		return false
	}
	for _, label := range strings.Split(host, ".") {
		if len(label) == 0 || len(label) > 63 || label[0] == '-' || label[len(label)-1] == '-' {
			return false
		}
		for _, c := range label {
			if !(c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '-') {
				return false
			}
		}
	}
	return true
}

func hexID(s string) bool {
	if len(s) != 32 || strings.ToLower(s) != s {
		return false
	}
	_, err := hex.DecodeString(s)
	return err == nil
}

func (h *helper) read(p []byte) []byte {
	if !h.initialized {
		return []byte{1}
	}
	parts := strings.Split(string(p), "\n")
	if len(parts) != 4 {
		return []byte{1}
	}
	sha, err := parseHash(parts[0])
	if err != nil {
		return []byte{1}
	}
	total, err := strconv.ParseInt(parts[1], 10, 64)
	if err != nil || total <= 0 || total > maxObject {
		return []byte{1}
	}
	off, err := strconv.ParseInt(parts[2], 10, 64)
	if err != nil {
		return []byte{1}
	}
	want, err := strconv.Atoi(parts[3])
	if err != nil || off < 0 || want <= 0 || off > total || int64(want) > total-off {
		return []byte{1}
	}
	objectPath := "/LocalDriveV2Research/" + h.run + "/" + h.volume + "/" + sha + "-" + strconv.FormatInt(total, 10)
	if h.disposableFixture {
		if sha != disposableHash || total != 3 || off != 0 || want != 3 || h.charged != 0 {
			return []byte{1}
		}
		objectPath = "/LocalDriveV2Research/" + h.run + "-" + sha + "-3"
	}
	if total+1 > maxTransfer-h.charged {
		return []byte{1}
	}
	h.charged += total + 1
	if !h.disposableFixture && h.uploadToken != "" {
		h.transferTrace = ""
		body, result := h.getVerified(objectPath, int(total))
		if result != 0 {
			return append([]byte{result}, "key "+sha+"; "+h.transferTrace...)
		}
		if len(body) != int(total) {
			h.resetSession()
			return []byte{35}
		}
		if sha256.Sum256(body) != sha256Key(sha) {
			h.resetSession()
			return []byte{36}
		}
		return encodeRead(body, off, want)
	}
	link, size, err := h.lookup(objectPath)
	if errors.Is(err, errUnapprovedDownload) {
		var rejected *unapprovedDownloadError
		if errors.As(err, &rejected) && validHost(rejected.host) {
			return append([]byte{2}, []byte("host "+rejected.host)...)
		}
		return []byte{2}
	}
	if err != nil {
		switch err {
		case loginRejected:
			return []byte{37}
		case loginNetwork:
			return []byte{25}
		case loginThrottled:
			return []byte{28}
		case loginForbidden:
			return []byte{27}
		case loginProtocol, loginRedirect:
			return []byte{20}
		}
		return []byte{3}
	}
	if size != total {
		return []byte{35}
	}
	req, err := http.NewRequest(http.MethodGet, link, nil)
	if err != nil {
		return []byte{1}
	}
	req.Header.Set("Accept-Encoding", "identity")
	req.Header.Set("Range", "bytes=0-"+strconv.FormatInt(total-1, 10))
	resp, err := h.client.Do(req)
	if err != nil {
		return []byte{readNetworkFailure(err)}
	}
	defer resp.Body.Close()
	if resp.StatusCode == http.StatusUnauthorized {
		return []byte{37}
	}
	if resp.StatusCode == http.StatusTooManyRequests || resp.StatusCode >= 500 {
		return []byte{38}
	}
	encoding := resp.Header.Get("Content-Encoding")
	if resp.StatusCode != http.StatusPartialContent || (encoding != "" && encoding != "identity") {
		return []byte{20}
	}
	if resp.Header.Get("Content-Range") != fmt.Sprintf("bytes 0-%d/%d", total-1, total) ||
		(resp.ContentLength != -1 && resp.ContentLength != total) {
		return []byte{35}
	}
	body, err := io.ReadAll(io.LimitReader(resp.Body, total+1))
	if errors.Is(err, io.ErrUnexpectedEOF) {
		return []byte{35}
	}
	if err != nil {
		return []byte{readNetworkFailure(err)}
	}
	if int64(len(body)) != total {
		return []byte{35}
	}
	digest := sha256.Sum256(body)
	if !bytesEqual(digest[:], sha) {
		return []byte{36}
	}
	return encodeRead(body, off, want)
}

func readNetworkFailure(err error) byte {
	var timeout interface{ Timeout() bool }
	if errors.As(err, &timeout) && timeout.Timeout() {
		return 34
	}
	return 25
}

func sha256Key(sha string) (digest [32]byte) { _, _ = hex.Decode(digest[:], []byte(sha)); return }

func encodeRead(body []byte, off int64, want int) []byte {
	out := make([]byte, 9+want)
	out[0] = 0
	putInt64(out[1:], off)
	copy(out[9:], body[off:off+int64(want)])
	return out
}

func (h *helper) lookup(objectPath string) (string, int64, error) {
	target, _ := json.Marshal([]string{objectPath})
	var result struct {
		Errno *int `json:"errno"`
		Info  []struct {
			Errno     *int   `json:"errno"`
			Path      string `json:"path"`
			Size      int64  `json:"size"`
			Directory int    `json:"isdir"`
			Link      string `json:"dlink"`
		} `json:"info"`
	}
	args := url.Values{"target": {string(target)}, "dlink": {"1"}}
	cookie := h.cookies[h.origin]["/api/filemetas"]
	if cookie == "" {
		return "", 0, loginRejected
	}
	if err := h.apiGet("/api/filemetas", cookie, args, &result); err != nil {
		return "", 0, err
	}
	if result.Errno == nil {
		return "", 0, loginProtocol
	}
	if *result.Errno == -6 {
		return "", 0, loginRejected
	}
	if *result.Errno != 0 {
		return "", 0, loginProtocol
	}
	if len(result.Info) != 1 {
		return "", 0, errors.New("object metadata unavailable")
	}
	item := result.Info[0]
	if (item.Errno != nil && *item.Errno != 0) || item.Path != objectPath || item.Directory != 0 || item.Size <= 0 {
		return "", 0, errors.New("object metadata did not match exact key")
	}
	link, err := url.Parse(item.Link)
	if err != nil {
		return "", 0, errUnapprovedDownload
	}
	if link.Scheme != "https" || link.Host != strings.TrimPrefix(h.origin, "https://") || link.User != nil || link.Fragment != "" {
		host := strings.ToLower(link.Hostname())
		if validHost(host) {
			return "", 0, &unapprovedDownloadError{host: host}
		}
		return "", 0, errUnapprovedDownload
	}
	return link.String(), item.Size, nil
}

func (h *helper) apiGet(path, cookie string, query url.Values, output any) error {
	if query == nil {
		query = make(url.Values)
	}
	query.Set("app_id", "250528")
	query.Set("channel", "dubox")
	query.Set("clienttype", "0")
	req, err := http.NewRequest(http.MethodGet, h.origin+path+"?"+query.Encode(), nil)
	if err != nil {
		return err
	}
	req.Header.Set("Cookie", cookie)
	req.Header.Set("User-Agent", providerUserAgent)
	req.Header.Set("Referer", h.origin)
	req.Header.Set("X-Requested-With", "XMLHttpRequest")
	req.Header.Set("Accept", "application/json")
	req.Header.Set("Accept-Encoding", "identity")
	resp, err := h.client.Do(req)
	if err != nil {
		return loginNetwork
	}
	defer resp.Body.Close()
	switch resp.StatusCode {
	case http.StatusOK:
	case http.StatusUnauthorized:
		return loginRejected
	case http.StatusForbidden:
		return loginForbidden
	case http.StatusTooManyRequests:
		return loginThrottled
	default:
		if resp.StatusCode >= 300 && resp.StatusCode < 400 {
			return loginRedirect
		}
		return loginProtocol
	}
	encoding := resp.Header.Get("Content-Encoding")
	if (encoding != "" && encoding != "identity") || resp.ContentLength > 1<<20 {
		return loginProtocol
	}
	data, err := io.ReadAll(io.LimitReader(resp.Body, 1<<20+1))
	if err != nil || len(data) > 1<<20 || json.Unmarshal(data, output) != nil {
		return loginProtocol
	}
	return nil
}
func safePart(s string) bool {
	if len(s) == 0 || len(s) > 128 {
		return false
	}
	for _, r := range s {
		if !(r >= 'a' && r <= 'z' || r >= 'A' && r <= 'Z' || r >= '0' && r <= '9' || r == '-' || r == '_') {
			return false
		}
	}
	return true
}
func parseHash(s string) (string, error) {
	if len(s) != 64 {
		return "", errors.New("hash")
	}
	_, e := hex.DecodeString(s)
	return strings.ToLower(s), e
}
func bytesEqual(a []byte, s string) bool { return hex.EncodeToString(a) == s }
func putInt64(b []byte, n int64)         { binary.LittleEndian.PutUint64(b, uint64(n)) }
func readFrame(r *bufio.Reader) (byte, uint32, []byte, error) {
	h := make([]byte, 16)
	if _, e := io.ReadFull(r, h); e != nil {
		return 0, 0, nil, e
	}
	if binary.LittleEndian.Uint32(h) != magic || binary.LittleEndian.Uint16(h[4:]) != protocolVersion || h[7] != 0 {
		return 0, 0, nil, errors.New("frame")
	}
	n := binary.LittleEndian.Uint32(h[8:])
	limit := uint32(maxControl)
	if h[6] == 3 || h[6] == 5 {
		limit = maxUpload + 64
	}
	if n > limit {
		return 0, 0, nil, errors.New("frame size")
	}
	p := make([]byte, n)
	_, e := io.ReadFull(r, p)
	return h[6], uint32(h[12]) | uint32(h[13])<<8 | uint32(h[14])<<16 | uint32(h[15])<<24, p, e
}
func writeFrame(w io.Writer, t byte, id uint32, p []byte) error {
	h := make([]byte, 16)
	h[0] = byte(magic & 0xff)
	h[1] = byte((magic >> 8) & 0xff)
	h[2] = byte((magic >> 16) & 0xff)
	h[3] = byte((magic >> 24) & 0xff)
	h[4] = protocolVersion
	h[6] = t
	n := uint32(len(p))
	for i := 0; i < 4; i++ {
		h[8+i] = byte(n >> uint(8*i))
		h[12+i] = byte(id >> uint(8*i))
	}
	if _, err := w.Write(h); err != nil {
		return err
	}
	_, err := w.Write(p)
	return err
}
