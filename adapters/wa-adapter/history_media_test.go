package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"

	"go.mau.fi/whatsmeow"
	"go.mau.fi/whatsmeow/proto/waE2E"
	"go.mau.fi/whatsmeow/types"
	"google.golang.org/protobuf/proto"
)

func testImageMessage(caption string) *waE2E.Message {
	msg := &waE2E.Message{
		ImageMessage: &waE2E.ImageMessage{
			Mimetype: proto.String("image/jpeg"),
			Caption:  proto.String(caption),
		},
	}
	return msg
}

func TestHistoryMediaResourceIDAndCacheBounds(t *testing.T) {
	groupJID := types.NewJID("120363000000000010", types.GroupServer)
	withDevice := groupJID
	withDevice.Device = 3

	wantID := "whatsapp-history:120363000000000010@g.us:MSG-1"
	if got := newHistoryMediaResourceID(withDevice, "MSG-1"); got != wantID {
		t.Fatalf("resource id = %q, want normalized %q", got, wantID)
	}
	if got := newHistoryMediaResourceID(groupJID, ""); got != "" {
		t.Fatalf("empty message id produced resource id %q", got)
	}
	if got := newHistoryMediaResourceID(types.EmptyJID, "MSG-1"); got != "" {
		t.Fatalf("empty chat produced resource id %q", got)
	}

	msg := testImageMessage("cache bounds")
	cache := newHistoryMediaCache(1<<20, 2)
	if !cache.put("r1", msg) || !cache.put("r2", msg) {
		t.Fatal("initial cache puts failed")
	}
	if cache.len() != 2 || cache.bytesUsed() <= 0 {
		t.Fatalf("unexpected cache usage: entries=%d bytes=%d", cache.len(), cache.bytesUsed())
	}
	before := cache.bytesUsed()
	if cache.put("r3", msg) != true {
		t.Fatal("put r3 failed")
	}
	if cache.len() != 2 {
		t.Fatalf("cache entries = %d, want maxEntries=2", cache.len())
	}
	if _, ok := cache.get("r1"); ok {
		t.Fatal("least-recently-used entry r1 survived eviction")
	}
	if _, ok := cache.get("r2"); !ok {
		t.Fatal("entry r2 was evicted")
	}

	// get(r2) made r2 most recently used, so inserting r4 must evict r3.
	if !cache.put("r4", msg) {
		t.Fatal("put r4 failed")
	}
	if _, ok := cache.get("r3"); ok {
		t.Fatal("r3 should have been evicted after r2 was touched")
	}
	if _, ok := cache.get("r2"); !ok {
		t.Fatal("recently touched r2 was evicted")
	}

	// Replacing an entry retains its resolved URL and does not double-count it.
	cache.setResolvedURL("r4", "/media/hist?token=signed")
	if !cache.put("r4", testImageMessage("updated caption")) {
		t.Fatal("re-put r4 failed")
	}
	snapshot, ok := cache.get("r4")
	if !ok || snapshot.resolved != "/media/hist?token=signed" {
		t.Fatalf("re-put lost resolved URL: ok=%v url=%q", ok, snapshot.resolved)
	}
	if cache.len() != 2 || cache.bytesUsed() > 1<<20 {
		t.Fatalf("cache limits broken after re-put: entries=%d bytes=%d", cache.len(), cache.bytesUsed())
	}

	tiny := newHistoryMediaCache(1, 10)
	if tiny.put("r1", msg) || tiny.len() != 0 || tiny.bytesUsed() != 0 {
		t.Fatal("entry larger than maxBytes was retained")
	}
	unbounded := newHistoryMediaCache(1<<20, 10)
	if unbounded.put("text", &waE2E.Message{Conversation: proto.String("hello")}) {
		t.Fatal("non-downloadable message was cached")
	}
	if unbounded.put("nil", nil) {
		t.Fatal("nil message was cached")
	}
	_ = before
}

func TestDownloadableMediaFromMessage(t *testing.T) {
	tests := []struct {
		name         string
		message      *waE2E.Message
		wantOK       bool
		wantFileName string
		wantMime     string
	}{
		{name: "nil", message: nil},
		{name: "text only", message: &waE2E.Message{Conversation: proto.String("hello")}},
		{
			name:         "image",
			message:      &waE2E.Message{ImageMessage: &waE2E.ImageMessage{Mimetype: proto.String("image/png")}},
			wantOK:       true,
			wantFileName: "image.jpg",
			wantMime:     "image/png",
		},
		{
			name:         "video",
			message:      &waE2E.Message{VideoMessage: &waE2E.VideoMessage{Mimetype: proto.String("video/mp4")}},
			wantOK:       true,
			wantFileName: "video.mp4",
			wantMime:     "video/mp4",
		},
		{
			name:         "audio",
			message:      &waE2E.Message{AudioMessage: &waE2E.AudioMessage{Mimetype: proto.String("audio/ogg")}},
			wantOK:       true,
			wantFileName: "voice.ogg",
			wantMime:     "audio/ogg",
		},
		{
			name:         "document keeps its name",
			message:      &waE2E.Message{DocumentMessage: &waE2E.DocumentMessage{FileName: proto.String("report.pdf"), Mimetype: proto.String("application/pdf")}},
			wantOK:       true,
			wantFileName: "report.pdf",
			wantMime:     "application/pdf",
		},
		{
			name:         "document without a name",
			message:      &waE2E.Message{DocumentMessage: &waE2E.DocumentMessage{Mimetype: proto.String("application/octet-stream")}},
			wantOK:       true,
			wantFileName: "document.bin",
			wantMime:     "application/octet-stream",
		},
		{
			name:         "sticker",
			message:      &waE2E.Message{StickerMessage: &waE2E.StickerMessage{Mimetype: proto.String("image/webp")}},
			wantOK:       true,
			wantFileName: "sticker.webp",
			wantMime:     "image/webp",
		},
	}
	for _, tc := range tests {
		t.Run(tc.name, func(t *testing.T) {
			spec, ok := downloadableMediaFromMessage(tc.message)
			if ok != tc.wantOK {
				t.Fatalf("downloadableMediaFromMessage ok=%v, want %v", ok, tc.wantOK)
			}
			if !tc.wantOK {
				return
			}
			if spec.message == nil || spec.fileName != tc.wantFileName || spec.mimeType != tc.wantMime {
				t.Fatalf("spec = {message:%v fileName:%q mime:%q}, want fileName %q mime %q",
					spec.message != nil, spec.fileName, spec.mimeType, tc.wantFileName, tc.wantMime)
			}
		})
	}
}

func callMediaResolveForTest(t *testing.T, b *Bridge, envelopes <-chan HubEnvelope, id, rawParams string) testWireResponse {
	t.Helper()
	b.handleMediaResolve(context.Background(), CallRequest{
		ID:     id,
		Action: "media.resolve",
		Params: json.RawMessage(rawParams),
	})
	response := decodeWireResponse(t, waitHubEnvelope(t, envelopes))
	if response.ID != id {
		t.Fatalf("response id = %q, want %q", response.ID, id)
	}
	return response
}

func TestHandleMediaResolveDownloadsUploadsAndCaches(t *testing.T) {
	png := testPNG(t)
	var mu sync.Mutex
	uploads := 0
	var uploadedToken, uploadedMime, uploadedName string
	var uploadedBody []byte

	hub := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/media/upload" {
			http.NotFound(w, r)
			return
		}
		if r.Header.Get("X-Adapter-Token") != "hub-secret" {
			t.Errorf("history media upload missing X-Adapter-Token")
			http.Error(w, "unauthorized", http.StatusUnauthorized)
			return
		}
		file, header, err := r.FormFile("file")
		if err != nil {
			t.Errorf("history media upload missing file: %v", err)
			http.Error(w, "missing file", http.StatusBadRequest)
			return
		}
		content, err := io.ReadAll(file)
		_ = file.Close()
		if err != nil {
			t.Errorf("read history media upload: %v", err)
			http.Error(w, "bad file", http.StatusBadRequest)
			return
		}
		mu.Lock()
		uploads++
		uploadedToken = r.Header.Get("X-Adapter-Token")
		uploadedMime = r.Header.Get("X-Mime-Type")
		uploadedName = header.Filename
		uploadedBody = content
		mu.Unlock()
		w.Header().Set("Content-Type", "application/json")
		_, _ = io.WriteString(w, `{"media_id":"hist-1","url":"/media/hist-1?token=signed-history%2Bvalue"}`)
	}))
	defer hub.Close()

	b, envelopes := newTestWSBridge(t, hub.URL, "hub-secret")
	b.httpBase = hub.URL
	b.httpClient = hub.Client()
	b.historyMedia = newHistoryMediaCache(1<<20, 16)

	chatJID := types.NewJID("120363000000000011", types.GroupServer)
	msg := &waE2E.Message{ImageMessage: &waE2E.ImageMessage{Mimetype: proto.String("image/png")}}
	if !b.cacheHistoryMedia(chatJID, "MID-1", msg) {
		t.Fatal("failed to seed history media cache")
	}
	resourceID := newHistoryMediaResourceID(chatJID, "MID-1")

	downloadCalls := 0
	var downloaded whatsmeow.DownloadableMessage
	b.downloadMedia = func(ctx context.Context, dm whatsmeow.DownloadableMessage) ([]byte, error) {
		downloadCalls++
		downloaded = dm
		return png, nil
	}
	params, _ := json.Marshal(map[string]string{"resource_id": resourceID})

	response := callMediaResolveForTest(t, b, envelopes, "resolve-1", string(params))
	if !response.Ok {
		t.Fatalf("media.resolve failed: %+v", response)
	}
	const wantURL = "/media/hist-1?token=signed-history%2Bvalue"
	if got := response.Data["url"]; got != wantURL {
		t.Fatalf("media.resolve url = %#v, want %q", got, wantURL)
	}
	if downloadCalls != 1 {
		t.Fatalf("download calls = %d, want 1", downloadCalls)
	}
	if downloaded != msg.GetImageMessage() {
		t.Fatalf("download got %T, want the cached *waE2E.ImageMessage", downloaded)
	}
	snapshot, ok := b.historyMedia.get(resourceID)
	if !ok || snapshot.resolved != wantURL {
		t.Fatalf("cache did not retain resolved URL: ok=%v url=%q", ok, snapshot.resolved)
	}

	mu.Lock()
	if uploads != 1 {
		mu.Unlock()
		t.Fatalf("uploads = %d, want 1", uploads)
	}
	if uploadedToken != "hub-secret" || uploadedMime != "image/png" || uploadedName != "image.jpg" {
		mu.Unlock()
		t.Fatalf("unexpected upload metadata: token=%q mime=%q name=%q", uploadedToken, uploadedMime, uploadedName)
	}
	if !bytes.Equal(uploadedBody, png) {
		mu.Unlock()
		t.Fatal("uploaded history media bytes differ from downloaded bytes")
	}
	mu.Unlock()

	// Once resolved, repeated calls return the same signed Hub URL without
	// asking WhatsApp or uploading the bytes again.
	response = callMediaResolveForTest(t, b, envelopes, "resolve-2", string(params))
	if !response.Ok || response.Data["url"] != wantURL {
		t.Fatalf("cached media.resolve = %+v, want ok with %q", response, wantURL)
	}
	if downloadCalls != 1 {
		t.Fatalf("cached media.resolve downloaded again: calls=%d", downloadCalls)
	}
	mu.Lock()
	if uploads != 1 {
		mu.Unlock()
		t.Fatalf("cached media.resolve uploaded again: uploads=%d", uploads)
	}
	mu.Unlock()
}

func TestHandleMediaResolveFailuresAreNotMemoized(t *testing.T) {
	png := testPNG(t)
	var mu sync.Mutex
	uploads := 0

	hub := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/media/upload" {
			http.NotFound(w, r)
			return
		}
		if r.Header.Get("X-Adapter-Token") != "hub-secret" {
			http.Error(w, "adapter token is required", http.StatusUnauthorized)
			return
		}
		file, _, err := r.FormFile("file")
		if err != nil {
			http.Error(w, "missing file", http.StatusBadRequest)
			return
		}
		_, _ = io.Copy(io.Discard, file)
		_ = file.Close()
		mu.Lock()
		uploads++
		mu.Unlock()
		w.Header().Set("Content-Type", "application/json")
		_, _ = io.WriteString(w, `{"media_id":"hist-fail-test","url":"/media/hist-fail-test?token=recovered"}`)
	}))
	defer hub.Close()

	b, envelopes := newTestWSBridge(t, hub.URL, "hub-secret")
	b.httpBase = hub.URL
	b.httpClient = hub.Client()
	b.historyMedia = newHistoryMediaCache(1<<20, 16)
	chatJID := types.NewJID("15550005555", types.DefaultUserServer)

	paramsFor := func(resourceID string) string {
		raw, _ := json.Marshal(map[string]string{"resource_id": resourceID})
		return string(raw)
	}

	t.Run("download failure then retry", func(t *testing.T) {
		if !b.cacheHistoryMedia(chatJID, "DOWNLOAD-FAIL", testImageMessage("")) {
			t.Fatal("seed cache failed")
		}
		resourceID := newHistoryMediaResourceID(chatJID, "DOWNLOAD-FAIL")
		b.downloadMedia = func(ctx context.Context, dm whatsmeow.DownloadableMessage) ([]byte, error) {
			return nil, errors.New("media not available offline")
		}
		response := callMediaResolveForTest(t, b, envelopes, "resolve-download-fail", paramsFor(resourceID))
		if response.Ok {
			t.Fatalf("download failure reported ok: %+v", response)
		}
		if !strings.Contains(response.Error, "history media download failed") ||
			!strings.Contains(response.Error, "media not available offline") {
			t.Fatalf("unexpected download error: %q", response.Error)
		}
		if snapshot, ok := b.historyMedia.get(resourceID); !ok || snapshot.resolved != "" {
			t.Fatalf("failed resolve cached a URL: ok=%v url=%q", ok, snapshot.resolved)
		}
		mu.Lock()
		if uploads != 0 {
			mu.Unlock()
			t.Fatalf("failed download uploaded %d times", uploads)
		}
		mu.Unlock()

		b.downloadMedia = func(ctx context.Context, dm whatsmeow.DownloadableMessage) ([]byte, error) {
			return png, nil
		}
		response = callMediaResolveForTest(t, b, envelopes, "resolve-download-retry", paramsFor(resourceID))
		if !response.Ok || response.Data["url"] != "/media/hist-fail-test?token=recovered" {
			t.Fatalf("retry after download failure = %+v", response)
		}
	})

	t.Run("empty download then retry", func(t *testing.T) {
		if !b.cacheHistoryMedia(chatJID, "EMPTY-DOWNLOAD", testImageMessage("")) {
			t.Fatal("seed cache failed")
		}
		resourceID := newHistoryMediaResourceID(chatJID, "EMPTY-DOWNLOAD")
		b.downloadMedia = func(ctx context.Context, dm whatsmeow.DownloadableMessage) ([]byte, error) {
			return []byte{}, nil
		}
		response := callMediaResolveForTest(t, b, envelopes, "resolve-empty-download", paramsFor(resourceID))
		if response.Ok || !strings.Contains(response.Error, "returned no data") {
			t.Fatalf("empty download response = %+v", response)
		}
		if snapshot, ok := b.historyMedia.get(resourceID); !ok || snapshot.resolved != "" {
			t.Fatalf("empty download cached a URL: ok=%v url=%q", ok, snapshot.resolved)
		}

		b.downloadMedia = func(ctx context.Context, dm whatsmeow.DownloadableMessage) ([]byte, error) {
			return png, nil
		}
		response = callMediaResolveForTest(t, b, envelopes, "resolve-empty-download-retry", paramsFor(resourceID))
		if !response.Ok {
			t.Fatalf("retry after empty download failed: %+v", response)
		}
	})

	t.Run("upload token failure then retry", func(t *testing.T) {
		if !b.cacheHistoryMedia(chatJID, "UPLOAD-FAIL", testImageMessage("")) {
			t.Fatal("seed cache failed")
		}
		resourceID := newHistoryMediaResourceID(chatJID, "UPLOAD-FAIL")
		b.downloadMedia = func(ctx context.Context, dm whatsmeow.DownloadableMessage) ([]byte, error) {
			return png, nil
		}
		b.adapterToken = ""
		response := callMediaResolveForTest(t, b, envelopes, "resolve-upload-fail", paramsFor(resourceID))
		if response.Ok {
			t.Fatalf("upload failure reported ok: %+v", response)
		}
		if !strings.Contains(response.Error, "history media upload failed") ||
			!strings.Contains(response.Error, "adapter token is not configured") {
			t.Fatalf("unexpected upload error: %q", response.Error)
		}
		if snapshot, ok := b.historyMedia.get(resourceID); !ok || snapshot.resolved != "" {
			t.Fatalf("failed upload cached a URL: ok=%v url=%q", ok, snapshot.resolved)
		}

		b.adapterToken = "hub-secret"
		response = callMediaResolveForTest(t, b, envelopes, "resolve-upload-retry", paramsFor(resourceID))
		if !response.Ok || response.Data["url"] != "/media/hist-fail-test?token=recovered" {
			t.Fatalf("retry after upload failure = %+v", response)
		}
	})
}

func TestHandleMediaResolveRejectsInvalidRequests(t *testing.T) {
	b, envelopes := newTestWSBridge(t, "http://127.0.0.1:1", "hub-secret")

	tests := []struct {
		name       string
		params     string
		wantErrSub string
	}{
		{name: "malformed json", params: `{`, wantErrSub: "invalid media.resolve params"},
		{name: "missing resource id", params: `{}`, wantErrSub: "requires resource_id"},
		{name: "unsupported resource", params: `{"resource_id":"https://example.com/avatar.png"}`, wantErrSub: "unsupported media resource_id"},
		{
			name:       "cache not initialised",
			params:     `{"resource_id":"whatsapp-history:15550006666@s.whatsapp.net:MID-1"}`,
			wantErrSub: "historical media is no longer available",
		},
	}
	for _, tc := range tests {
		t.Run(tc.name, func(t *testing.T) {
			response := callMediaResolveForTest(t, b, envelopes, "resolve-invalid", tc.params)
			if response.Ok || !strings.Contains(response.Error, tc.wantErrSub) {
				t.Fatalf("media.resolve invalid params response = %+v, want error containing %q", response, tc.wantErrSub)
			}
		})
	}

	b.historyMedia = newHistoryMediaCache(1<<20, 16)
	response := callMediaResolveForTest(t, b, envelopes, "resolve-missing", `{"resource_id":"whatsapp-history:15550006666@s.whatsapp.net:MISSING"}`)
	if response.Ok || !strings.Contains(response.Error, "cache miss") {
		t.Fatalf("missing resource response = %+v, want cache-miss error", response)
	}
}
