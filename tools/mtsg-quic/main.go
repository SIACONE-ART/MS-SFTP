// SPDX-License-Identifier: AGPL-3.0-only
// Pinned HTTPS for pairing only. File operations always require HTTP/3.
package main

import (
	"bufio"
	"bytes"
	"context"
	"crypto/sha256"
	"crypto/subtle"
	"crypto/tls"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"strconv"
	"strings"
	"sync/atomic"
	"time"

	"github.com/quic-go/quic-go/http3"
)

const maxFile int64 = 1 << 30
const maxPart int64 = 16 << 20

// Only the bounded data API shapes are allowed. Pairing is separate from v2.
func v2Route(method, path string) (bool, bool) {
	if method == "GET" && path == "/v2/capabilities" || method == "POST" && (path == "/v2/uploads" || path == "/v2/downloads") {
		return true, false
	}
	tail, upload := strings.CutPrefix(path, "/v2/uploads/")
	if !upload {
		var download bool
		tail, download = strings.CutPrefix(path, "/v2/downloads/")
		if !download {
			return false, false
		}
	}
	parts := strings.Split(tail, "/")
	id := parts[0]
	if len(id) != 32 || id != strings.ToLower(id) {
		return false, false
	}
	if _, err := hex.DecodeString(id); err != nil {
		return false, false
	}
	if len(parts) == 1 && (method == "GET" || method == "DELETE") {
		return true, false
	}
	if upload && len(parts) == 2 && parts[1] == "commit" && method == "POST" {
		return true, false
	}
	if len(parts) == 3 && parts[1] == "parts" && (upload && method == "PUT" || !upload && method == "GET") {
		index, err := strconv.Atoi(parts[2])
		if err == nil && index >= 0 && index < 32768 && strconv.Itoa(index) == parts[2] {
			return true, upload
		}
	}
	return false, false
}

type request struct {
	URL, Method, Token, Pin, Digest, Range string
	Length                                 int64
}
type response struct {
	Status       int
	Length       int64
	Digest       string
	ContentRange string `json:",omitempty"`
}

func hex32(s string) ([]byte, error) {
	if len(s) != 64 {
		return nil, errors.New("invalid hex")
	}
	return hex.DecodeString(s)
}

type countedReader struct {
	r     io.Reader
	count atomic.Int64
}

func (r *countedReader) Read(p []byte) (int, error) {
	n, e := r.r.Read(p)
	r.count.Add(int64(n))
	return n, e
}

// Permit a single explicit byte interval. Multipart and open-ended
// ranges have different response framing and are not used by the bridge.
func byteRange(value string) (first, last int64, ok bool) {
	raw, ok := strings.CutPrefix(value, "bytes=")
	if !ok {
		return 0, 0, false
	}
	begin, end, ok := strings.Cut(raw, "-")
	if !ok {
		return 0, 0, false
	}
	first, e1 := strconv.ParseInt(begin, 10, 64)
	last, e2 := strconv.ParseInt(end, 10, 64)
	return first, last, e1 == nil && e2 == nil && first >= 0 && last >= first && last < maxFile &&
		begin == strconv.FormatInt(first, 10) && end == strconv.FormatInt(last, 10)
}
func run() error {
	input := bufio.NewReaderSize(os.Stdin, 8192)
	line, err := input.ReadSlice('\n')
	if err != nil {
		return requestFormat
	}
	line = bytes.TrimPrefix(line, []byte{0xef, 0xbb, 0xbf})
	var q request
	if err = json.Unmarshal(line, &q); err != nil {
		return requestFormat
	}
	pin, err := hex32(q.Pin)
	if err != nil {
		return requestPin
	}
	u, err := url.Parse(q.URL)
	if err != nil || u.Scheme != "https" || u.Hostname() == "" || u.User != nil || u.RawQuery != "" || u.ForceQuery || u.Fragment != "" || u.Opaque != "" {
		return requestURL
	}
	pair := q.Method == "POST" && (u.EscapedPath() == "/v1/pair/request" || u.EscapedPath() == "/v1/pair/result")
	if !pair {
		if _, err = hex32(q.Token); err != nil {
			return requestToken
		}
	}
	isV2, part := v2Route(q.Method, u.Path)
	if isV2 && u.EscapedPath() != u.Path {
		return requestRoute
	}
	isFile := strings.HasPrefix(u.Path, "/v1/files/") && len(u.Path) > len("/v1/files/") && !strings.ContainsAny(strings.TrimPrefix(u.Path, "/v1/files/"), "/\\")
	if pair {
		if q.Token != "" || q.Digest != "" || q.Length <= 0 || q.Length > 4096 {
			return requestBody
		}
	} else if !isV2 && (q.Method != "GET" && q.Method != "PUT" || !isFile && u.Path != "/v1/files" && u.Path != "/v1/probe") {
		return requestRoute
	}
	var rangeFirst, rangeLast int64
	if q.Range != "" {
		var ok bool
		rangeFirst, rangeLast, ok = byteRange(q.Range)
		if !ok || q.Method != "GET" || !isFile {
			return requestBody
		}
	}
	var body io.Reader
	var counted *countedReader
	if pair {
		body = io.LimitReader(input, q.Length)
	} else if q.Method == "PUT" {
		limit := maxFile
		if part {
			limit = maxPart
		}
		if !(isFile || part) || q.Length < 0 || q.Length > limit || part && q.Length == 0 {
			return requestBody
		}
		if _, err = hex32(q.Digest); err != nil {
			return requestBody
		}
		if q.Length == 0 {
			body = http.NoBody
		} else {
			counted = &countedReader{r: io.LimitReader(input, q.Length)}
			body = counted
		}
	} else if isV2 && q.Method == "POST" && (u.Path == "/v2/uploads" || u.Path == "/v2/downloads") {
		if q.Length <= 0 || q.Length > 4096 || q.Digest != "" {
			return requestBody
		}
		counted = &countedReader{r: io.LimitReader(input, q.Length)}
		body = counted
	} else {
		if q.Length != 0 || q.Digest != "" {
			return requestBody
		}
		if q.Method == "POST" {
			body = http.NoBody
		}
	}
	var tlsFailure atomic.Value
	tlsConfig := &tls.Config{MinVersion: tls.VersionTLS13, InsecureSkipVerify: true, VerifyConnection: func(cs tls.ConnectionState) error {
		if len(cs.PeerCertificates) == 0 {
			tlsFailure.Store(certificateMissing)
			return certificateMissing
		}
		cert := cs.PeerCertificates[0]
		now := time.Now()
		sum := sha256.Sum256(cert.Raw)
		if now.Before(cert.NotBefore) || now.After(cert.NotAfter) {
			tlsFailure.Store(certificateDate)
			return certificateDate
		}
		if subtle.ConstantTimeCompare(sum[:], pin) != 1 {
			tlsFailure.Store(certificatePin)
			return certificatePin
		}
		return nil
	}}
	tr := &http3.Transport{TLSClientConfig: tlsConfig, MaxResponseHeaderBytes: 32 << 10, DisableCompression: true}
	defer tr.Close()
	client := &http.Client{Transport: tr, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	if pair {
		client.Transport = &http.Transport{TLSClientConfig: tlsConfig, DisableCompression: true, MaxResponseHeaderBytes: 16384}
		client.Timeout = 8 * time.Second
	}
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Minute)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, q.Method, u.String(), body)
	if err != nil {
		return err
	}
	if pair {
		req.ContentLength = q.Length
		req.Header.Set("Content-Type", "application/json")
	} else {
		req.Header.Set("Authorization", "Bearer "+q.Token)
	}
	if q.Method == "PUT" {
		req.ContentLength = q.Length
		req.Header.Set("X-Content-SHA256", q.Digest)
	}
	if isV2 && q.Method == "POST" {
		req.ContentLength = q.Length
		if u.Path == "/v2/uploads" || u.Path == "/v2/downloads" {
			req.Header.Set("Content-Type", "application/json")
		}
	}
	if q.Range != "" {
		req.Header.Set("Range", q.Range)
	}
	res, err := client.Do(req)
	if err != nil {
		if code, ok := tlsFailure.Load().(diagnostic); ok {
			return code
		}
		return transportDiagnostic(err, pair)
	}
	defer res.Body.Close()
	if res.StatusCode >= 200 && res.StatusCode < 300 && counted != nil && counted.count.Load() != q.Length {
		return responseStream
	}
	if (!pair && res.ProtoMajor != 3) || res.Header.Get("Content-Encoding") != "" {
		return responseProtocol
	}
	limit := maxFile
	if !isFile || q.Method == "PUT" {
		limit = 2 << 20
	}
	if isV2 && q.Method == "GET" && strings.HasPrefix(u.Path, "/v2/downloads/") && strings.Contains(u.Path, "/parts/") {
		limit = maxPart
	}
	if pair {
		limit = 16384
	}
	// Never stream an unbounded response, even for errors.
	if res.ContentLength > limit {
		return responseSize
	}
	contentRange := ""
	if q.Range != "" {
		if res.StatusCode == http.StatusOK {
			return responseRange
		}
		if res.StatusCode == http.StatusPartialContent {
			values := res.Header.Values("Content-Range")
			if len(values) != 1 {
				return responseRange
			}
			start, last, total := int64(-1), int64(-1), int64(-1)
			n, err := fmt.Sscanf(values[0], "bytes %d-%d/%d", &start, &last, &total)
			wantLast := min(rangeLast, total-1)
			if err != nil || n != 3 || start != rangeFirst || last != wantLast || last < start ||
				total <= 0 || total > maxFile || res.ContentLength != last-start+1 || values[0] != fmt.Sprintf("bytes %d-%d/%d", start, last, total) {
				return responseRange
			}
			contentRange = values[0]
			limit = res.ContentLength
		}
	}
	digest := ""
	if ds := res.Header.Values("X-Content-SHA256"); len(ds) == 1 {
		if _, err = hex32(ds[0]); err == nil {
			digest = ds[0]
		}
	}
	if err = json.NewEncoder(os.Stdout).Encode(response{res.StatusCode, res.ContentLength, digest, contentRange}); err != nil {
		return err
	}
	n, err := io.Copy(os.Stdout, io.LimitReader(res.Body, limit+1))
	if err != nil {
		return responseStream
	}
	if n > limit || res.ContentLength >= 0 && n != res.ContentLength {
		return responseStream
	}
	return nil
}

// Identifies the IPC protocol and capabilities without a network request.
const helperVersion = "MS-SFTP-MTSG-QUIC 1.9.0.1 IPC=1 API=v1,v2 DIAG=1"

func main() {
	if len(os.Args) == 2 && os.Args[1] == "--version" {
		fmt.Println(helperVersion)
		return
	}
	var err error
	if len(os.Args) == 1 {
		err = run()
	} else {
		err = requestFormat
	}
	if err != nil {
		var code diagnostic
		if !errors.As(err, &code) || descriptions[code] == "" {
			code = responseStream
		}
		fmt.Fprintf(os.Stderr, "MTSG-DIAG %s\n%s\n", code, descriptions[code])
		os.Exit(1)
	}
}
