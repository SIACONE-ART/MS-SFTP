// SPDX-License-Identifier: AGPL-3.0-only
package main

import (
	"context"
	"crypto/tls"
	"errors"
	"net"
	"syscall"

	"github.com/quic-go/quic-go"
)

// Only fixed codes and messages leave the helper's diagnostic pipe.
// URL, request metadata, peer-supplied errors and certificate data stay private.
type diagnostic string

func (d diagnostic) Error() string { return string(d) }

const (
	requestFormat      diagnostic = "REQUEST_FORMAT"
	requestURL         diagnostic = "REQUEST_URL"
	requestPin         diagnostic = "REQUEST_PIN"
	requestToken       diagnostic = "REQUEST_TOKEN"
	requestRoute       diagnostic = "REQUEST_ROUTE"
	requestBody        diagnostic = "REQUEST_BODY"
	certificateMissing diagnostic = "TLS_NO_CERT"
	certificateDate    diagnostic = "TLS_CERT_DATE"
	certificatePin     diagnostic = "TLS_PIN_MISMATCH"
	responseProtocol   diagnostic = "RESPONSE_PROTOCOL"
	responseSize       diagnostic = "RESPONSE_SIZE"
	responseRange      diagnostic = "RESPONSE_RANGE"
	responseStream     diagnostic = "RESPONSE_STREAM"
)

func transportDiagnostic(err error, pair bool) diagnostic {
	var cert diagnostic
	if errors.As(err, &cert) {
		return cert
	}
	var dns *net.DNSError
	if errors.As(err, &dns) {
		return "DNS_FAILED"
	}
	var handshake *quic.HandshakeTimeoutError
	if errors.As(err, &handshake) {
		return "QUIC_HANDSHAKE_TIMEOUT"
	}
	var version *quic.VersionNegotiationError
	if errors.As(err, &version) {
		return "QUIC_VERSION"
	}
	var wire *quic.TransportError
	if errors.As(err, &wire) {
		if wire.ErrorCode >= 0x100 && wire.ErrorCode <= 0x1ff {
			return "TLS_FAILED"
		}
		return "QUIC_TRANSPORT"
	}
	var alert tls.AlertError
	if errors.As(err, &alert) {
		return "TLS_FAILED"
	}
	var header tls.RecordHeaderError
	if errors.As(err, &header) {
		return "TLS_FAILED"
	}
	if errors.Is(err, syscall.ECONNREFUSED) {
		if pair {
			return "TCP_REFUSED"
		}
		return "UDP_REFUSED"
	}
	var timeout net.Error
	if errors.Is(err, context.DeadlineExceeded) || errors.As(err, &timeout) && timeout.Timeout() {
		if pair {
			return "TCP_TIMEOUT"
		}
		return "QUIC_TIMEOUT"
	}
	if pair {
		return "TCP_TRANSPORT"
	}
	return "QUIC_TRANSPORT"
}

var descriptions = map[diagnostic]string{
	requestFormat:            "Expected one UTF-8 JSON request line (maximum 8191 bytes).",
	requestURL:               "Expected an HTTPS URL for a supported MTSG API.",
	requestPin:               "Expected a 64-digit hexadecimal certificate fingerprint.",
	requestToken:             "Expected a 64-digit hexadecimal Data Token.",
	requestRoute:             "The method or API route is unsupported by this helper.",
	requestBody:              "The request body, length or digest is invalid.",
	certificateMissing:       "The peer did not send a certificate.",
	certificateDate:          "Check certificate validity and the local system clock.",
	certificatePin:           "The server certificate differs from the configured fingerprint.",
	"DNS_FAILED":             "Could not resolve the server name.",
	"QUIC_HANDSHAKE_TIMEOUT": "No QUIC handshake completed. Check the server UDP listener, firewall and NAT.",
	"QUIC_TIMEOUT":           "The QUIC operation timed out.",
	"QUIC_VERSION":           "The server and helper could not agree on a QUIC version.",
	"QUIC_TRANSPORT":         "The QUIC transport failed. Check the server UDP listener and network path.",
	"TLS_FAILED":             "The TLS handshake failed.",
	"TCP_REFUSED":            "The server refused the TCP pairing connection.",
	"TCP_TIMEOUT":            "The TCP pairing request timed out.",
	"TCP_TRANSPORT":          "The TCP pairing connection failed.",
	"UDP_REFUSED":            "The UDP endpoint refused the QUIC connection.",
	responseProtocol:         "Unexpected response protocol or encoding.",
	responseSize:             "The response length exceeded the helper limit.",
	responseRange:            "The server did not confirm the requested byte interval.",
	responseStream:           "The transfer stream ended early or did not match its declared length.",
}
