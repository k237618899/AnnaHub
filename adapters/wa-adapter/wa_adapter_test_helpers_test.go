package main

import (
	"encoding/base64"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"

	"github.com/gorilla/websocket"
)

// A valid 1x1 PNG, used by the upload and avatar tests so MIME sniffing sees
// real image bytes rather than only a fake signature.
const testPNGBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="

func testPNG(t *testing.T) []byte {
	t.Helper()
	data, err := base64.StdEncoding.DecodeString(testPNGBase64)
	if err != nil {
		t.Fatalf("decode test PNG: %v", err)
	}
	return data
}

// newTestWSBridge connects a Bridge.conn to a local WebSocket peer that records
// every JSON envelope the adapter sends. This lets handler tests assert the
// exact wire shape without starting WhatsApp or the real Hub.
func newTestWSBridge(t *testing.T, httpBase, token string) (*Bridge, <-chan HubEnvelope) {
	t.Helper()
	upgrader := websocket.Upgrader{CheckOrigin: func(*http.Request) bool { return true }}
	envelopes := make(chan HubEnvelope, 64)
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		conn, err := upgrader.Upgrade(w, r, nil)
		if err != nil {
			return
		}
		defer conn.Close()
		for {
			var envelope HubEnvelope
			if err := conn.ReadJSON(&envelope); err != nil {
				return
			}
			select {
			case envelopes <- envelope:
			default:
			}
		}
	}))
	wsURL := "ws" + strings.TrimPrefix(server.URL, "http")
	dialer := websocket.Dialer{HandshakeTimeout: 2 * time.Second}
	conn, resp, err := dialer.Dial(wsURL, nil)
	if resp != nil && resp.Body != nil {
		_ = resp.Body.Close()
	}
	if err != nil {
		server.Close()
		t.Fatalf("dial test websocket: %v", err)
	}
	b := &Bridge{
		httpBase:     httpBase,
		adapterToken: token,
		conn:         conn,
		httpClient:   &http.Client{Timeout: 5 * time.Second},
	}
	t.Cleanup(func() {
		_ = conn.Close()
		server.Close()
	})
	return b, envelopes
}

func waitHubEnvelope(t *testing.T, envelopes <-chan HubEnvelope) HubEnvelope {
	t.Helper()
	select {
	case envelope := <-envelopes:
		return envelope
	case <-time.After(5 * time.Second):
		t.Fatal("timed out waiting for a Hub envelope")
		return HubEnvelope{}
	}
}

type testWireResponse struct {
	ID    string                 `json:"id"`
	Ok    bool                   `json:"ok"`
	Data  map[string]interface{} `json:"data"`
	Error string                 `json:"error"`
}

func decodeWireResponse(t *testing.T, envelope HubEnvelope) testWireResponse {
	t.Helper()
	if envelope.Type != "response" {
		t.Fatalf("expected response envelope, got %q", envelope.Type)
	}
	raw, err := json.Marshal(envelope.Payload)
	if err != nil {
		t.Fatalf("marshal response payload: %v", err)
	}
	var response testWireResponse
	if err := json.Unmarshal(raw, &response); err != nil {
		t.Fatalf("decode response payload: %v", err)
	}
	return response
}

func waitForCondition(t *testing.T, timeout time.Duration, description string, condition func() bool) {
	t.Helper()
	deadline := time.Now().Add(timeout)
	for time.Now().Before(deadline) {
		if condition() {
			return
		}
		time.Sleep(5 * time.Millisecond)
	}
	t.Fatalf("timed out waiting for %s", description)
}
