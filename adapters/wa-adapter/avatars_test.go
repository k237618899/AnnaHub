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
	"sync/atomic"
	"testing"
	"time"

	"go.mau.fi/whatsmeow/types"
)

func TestUploadToHubMediaSendsTokenAndKeepsSignedURL(t *testing.T) {
	png := testPNG(t)
	var mu sync.Mutex
	var gotToken, gotMime, gotFilename, gotDisposition string
	var gotContent []byte

	hub := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/media/upload" {
			http.NotFound(w, r)
			return
		}
		file, header, err := r.FormFile("file")
		if err != nil {
			t.Errorf("form file missing: %v", err)
			http.Error(w, "missing file", http.StatusBadRequest)
			return
		}
		content, err := io.ReadAll(file)
		_ = file.Close()
		if err != nil {
			t.Errorf("read uploaded file: %v", err)
			http.Error(w, "bad file", http.StatusBadRequest)
			return
		}
		mu.Lock()
		gotToken = r.Header.Get("X-Adapter-Token")
		gotMime = r.Header.Get("X-Mime-Type")
		gotFilename = header.Filename
		gotDisposition = header.Header.Get("Content-Disposition")
		gotContent = content
		mu.Unlock()

		w.Header().Set("Content-Type", "application/json")
		_, _ = io.WriteString(w, `{"media_id":"m1","url":"/media/m1?token=hmac%2Bvalue"}`)
	}))
	defer hub.Close()

	b := &Bridge{httpBase: hub.URL, adapterToken: " adapter-secret ", httpClient: hub.Client()}
	url, err := b.uploadToHubMedia(context.Background(), png, "../頭像.png", "image/png")
	if err != nil {
		t.Fatalf("uploadToHubMedia returned error: %v", err)
	}
	if url != "/media/m1?token=hmac%2Bvalue" {
		t.Fatalf("signed URL changed: got %q", url)
	}

	mu.Lock()
	defer mu.Unlock()
	if gotToken != "adapter-secret" {
		t.Fatalf("X-Adapter-Token = %q, want adapter-secret", gotToken)
	}
	if gotMime != "image/png" {
		t.Fatalf("X-Mime-Type = %q, want image/png", gotMime)
	}
	if gotFilename != "頭像.png" {
		t.Fatalf("uploaded filename = %q, want 頭像.png", gotFilename)
	}
	if !strings.Contains(gotDisposition, `filename="__.png"`) ||
		!strings.Contains(gotDisposition, `filename*=UTF-8''%E9%A0%AD%E5%83%8F.png`) {
		t.Fatalf("unexpected Content-Disposition %q", gotDisposition)
	}
	if !bytes.Equal(gotContent, png) {
		t.Fatal("uploaded body does not match the PNG bytes")
	}
}

func TestUploadToHubMediaRequiresTokenAndPropagatesHubError(t *testing.T) {
	png := testPNG(t)
	ctx := context.Background()

	t.Run("missing token never uploads", func(t *testing.T) {
		requested := false
		hub := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			requested = true
			http.Error(w, "should not be called", http.StatusInternalServerError)
		}))
		defer hub.Close()

		b := &Bridge{httpBase: hub.URL, adapterToken: "  ", httpClient: hub.Client()}
		url, err := b.uploadToHubMedia(ctx, png, "avatar.png", "image/png")
		if err == nil || !strings.Contains(err.Error(), "adapter token is not configured") {
			t.Fatalf("expected missing-token error, got url=%q err=%v", url, err)
		}
		if requested {
			t.Fatal("upload request was sent without an adapter token")
		}
	})

	t.Run("empty body rejected", func(t *testing.T) {
		b := &Bridge{httpBase: "http://127.0.0.1:1", adapterToken: "secret"}
		if _, err := b.uploadToHubMedia(ctx, nil, "empty.png", "image/png"); err == nil ||
			!strings.Contains(err.Error(), "empty media") {
			t.Fatalf("expected empty-media error, got %v", err)
		}
	})

	t.Run("hub error body is returned", func(t *testing.T) {
		var gotToken string
		hub := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			gotToken = r.Header.Get("X-Adapter-Token")
			w.Header().Set("Content-Type", "application/json")
			w.WriteHeader(http.StatusUnauthorized)
			_, _ = io.WriteString(w, `{"error":"Valid adapter token is required"}`)
		}))
		defer hub.Close()

		b := &Bridge{httpBase: hub.URL, adapterToken: "wrong-token", httpClient: hub.Client()}
		url, err := b.uploadToHubMedia(ctx, png, "avatar.png", "image/png")
		if err == nil || !strings.Contains(err.Error(), "HTTP 401") ||
			!strings.Contains(err.Error(), "Valid adapter token is required") {
			t.Fatalf("expected hub error detail, got url=%q err=%v", url, err)
		}
		if gotToken != "wrong-token" {
			t.Fatalf("token sent to hub = %q, want wrong-token", gotToken)
		}
	})
}

func TestDoFetchAvatarUploadsAndCachesByJID(t *testing.T) {
	png := testPNG(t)
	var mu sync.Mutex
	var uploads, avatarGets int
	var uploadedName, uploadedMime, uploadedToken string
	var uploadedData []byte

	hub := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/avatar.png":
			mu.Lock()
			avatarGets++
			mu.Unlock()
			w.Header().Set("Content-Type", "image/png")
			_, _ = w.Write(png)
		case "/avatar.html":
			w.Header().Set("Content-Type", "text/html")
			_, _ = io.WriteString(w, "<!doctype html><html><body>not an avatar</body></html>")
		case "/media/upload":
			if r.Header.Get("X-Adapter-Token") != "hub-secret" {
				t.Errorf("upload was missing X-Adapter-Token")
				http.Error(w, "unauthorized", http.StatusUnauthorized)
				return
			}
			file, header, err := r.FormFile("file")
			if err != nil {
				t.Errorf("avatar upload missing file: %v", err)
				http.Error(w, "missing file", http.StatusBadRequest)
				return
			}
			content, _ := io.ReadAll(file)
			_ = file.Close()
			mu.Lock()
			uploads++
			uploadedName = header.Filename
			uploadedMime = header.Header.Get("Content-Type")
			uploadedToken = r.Header.Get("X-Adapter-Token")
			uploadedData = content
			mu.Unlock()
			w.Header().Set("Content-Type", "application/json")
			_, _ = io.WriteString(w, `{"media_id":"av1","url":"/media/av1?token=signed-avatar"}`)
		default:
			http.NotFound(w, r)
		}
	}))
	defer hub.Close()

	b, _ := newTestWSBridge(t, hub.URL, "hub-secret")
	groupJID := types.NewJID("120363000000000001", types.GroupServer)
	var hookMu sync.Mutex
	hookCalls := 0
	var queriedJIDs []types.JID
	b.profilePictureInfo = func(ctx context.Context, jid types.JID) (*types.ProfilePictureInfo, error) {
		hookMu.Lock()
		hookCalls++
		queriedJIDs = append(queriedJIDs, jid)
		hookMu.Unlock()
		return &types.ProfilePictureInfo{URL: hub.URL + "/avatar.png", ID: "pic-1", Type: "image"}, nil
	}

	gotURL, refreshed := b.doFetchAvatar(groupJID)
	if !refreshed || gotURL != "/media/av1?token=signed-avatar" {
		t.Fatalf("first avatar fetch = (%q, %v), want signed Hub URL and refreshed=true", gotURL, refreshed)
	}

	hookMu.Lock()
	if hookCalls != 1 || len(queriedJIDs) != 1 {
		hookMu.Unlock()
		t.Fatalf("profile picture hook calls = %d (%v), want one group lookup", hookCalls, queriedJIDs)
	}
	queried := queriedJIDs[0]
	hookMu.Unlock()
	if queried.Server != types.GroupServer || queried.String() != groupJID.String() {
		t.Fatalf("group avatar was queried with %s, want group JID %s", queried, groupJID)
	}

	mu.Lock()
	if uploads != 1 {
		mu.Unlock()
		t.Fatalf("uploads = %d, want 1", uploads)
	}
	if uploadedName != "avatar.png" || uploadedMime != "image/png" || uploadedToken != "hub-secret" {
		mu.Unlock()
		t.Fatalf("unexpected upload metadata: name=%q mime=%q token=%q", uploadedName, uploadedMime, uploadedToken)
	}
	if !bytes.Equal(uploadedData, png) {
		mu.Unlock()
		t.Fatal("uploaded avatar bytes differ from downloaded bytes")
	}
	mu.Unlock()

	if cached := b.cachedAvatarURL(groupJID); cached != gotURL {
		t.Fatalf("cached avatar URL = %q, want %q", cached, gotURL)
	}
	if cached, refresh := b.lookupAvatar(groupJID); cached != gotURL || refresh {
		t.Fatalf("lookupAvatar after success = (%q, %v), want (%q, false)", cached, refresh, gotURL)
	}

	// A second call inside the TTL must reuse the in-memory cache: no profile
	// lookup, no image GET and no Hub upload.
	againURL, refreshedAgain := b.doFetchAvatar(groupJID)
	if refreshedAgain || againURL != gotURL {
		t.Fatalf("cached avatar fetch = (%q, %v), want (%q, false)", againURL, refreshedAgain, gotURL)
	}
	if viaMessage := b.avatarURLForJID(groupJID); viaMessage != gotURL {
		t.Fatalf("avatarURLForJID = %q, want cached %q", viaMessage, gotURL)
	}
	hookMu.Lock()
	if hookCalls != 1 {
		hookMu.Unlock()
		t.Fatalf("cache miss path performed another profile lookup: %d", hookCalls)
	}
	hookMu.Unlock()
	mu.Lock()
	if uploads != 1 || avatarGets != 1 {
		mu.Unlock()
		t.Fatalf("cache miss path performed extra work: uploads=%d imageGets=%d", uploads, avatarGets)
	}
	mu.Unlock()

	// An HTML response must never be forwarded to the Hub as an avatar.
	htmlJID := types.NewJID("15550002222", types.DefaultUserServer)
	b.profilePictureInfo = func(ctx context.Context, jid types.JID) (*types.ProfilePictureInfo, error) {
		return &types.ProfilePictureInfo{URL: hub.URL + "/avatar.html"}, nil
	}
	if url, refreshed := b.doFetchAvatar(htmlJID); refreshed || url != "" {
		t.Fatalf("HTML avatar response was accepted: (%q, %v)", url, refreshed)
	}
	mu.Lock()
	if uploads != 1 {
		mu.Unlock()
		t.Fatalf("HTML avatar response was uploaded: uploads=%d", uploads)
	}
	mu.Unlock()

	// A profile lookup failure is recorded in the negative cache and does not
	// turn into a per-message retry storm.
	failingJID := types.NewJID("15550003333", types.DefaultUserServer)
	failingCalls := 0
	b.profilePictureInfo = func(ctx context.Context, jid types.JID) (*types.ProfilePictureInfo, error) {
		failingCalls++
		return nil, errors.New("simulated transient profile failure")
	}
	if url, refreshed := b.doFetchAvatar(failingJID); refreshed || url != "" {
		t.Fatalf("failed avatar lookup returned (%q, %v)", url, refreshed)
	}
	if url, refresh := b.lookupAvatar(failingJID); url != "" || refresh {
		t.Fatalf("failed avatar is immediately retryable: (%q, %v)", url, refresh)
	}
	if _, _ = b.doFetchAvatar(failingJID); failingCalls != 1 {
		t.Fatalf("failure backoff was ignored, profile calls = %d, want 1", failingCalls)
	}
}

func TestRefreshDirectoryAvatarsEmitsContactAndGroupURLs(t *testing.T) {
	png := testPNG(t)
	var uploads atomic.Int32
	hub := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/avatar.png":
			w.Header().Set("Content-Type", "image/png")
			_, _ = w.Write(png)
		case "/media/upload":
			if r.Header.Get("X-Adapter-Token") != "hub-secret" {
				t.Errorf("directory avatar upload missing token")
				http.Error(w, "unauthorized", http.StatusUnauthorized)
				return
			}
			file, _, err := r.FormFile("file")
			if err != nil {
				t.Errorf("directory avatar upload missing file: %v", err)
				http.Error(w, "missing file", http.StatusBadRequest)
				return
			}
			_, _ = io.Copy(io.Discard, file)
			_ = file.Close()
			uploads.Add(1)
			w.Header().Set("Content-Type", "application/json")
			_, _ = io.WriteString(w, `{"media_id":"dir-av","url":"/media/dir-av?token=signed-dir-avatar"}`)
		default:
			http.NotFound(w, r)
		}
	}))
	defer hub.Close()

	b, envelopes := newTestWSBridge(t, hub.URL, "hub-secret")
	contactJID := types.NewJID("15551234567", types.DefaultUserServer)
	groupJID := types.NewJID("120363000000000002", types.GroupServer)
	var mu sync.Mutex
	requested := make(map[string]bool)
	b.profilePictureInfo = func(ctx context.Context, jid types.JID) (*types.ProfilePictureInfo, error) {
		mu.Lock()
		requested[jid.String()] = true
		mu.Unlock()
		return &types.ProfilePictureInfo{URL: hub.URL + "/avatar.png", ID: "pic-" + jid.String()}, nil
	}

	contacts := []HubContact{{
		Platform: platformID, UserID: "whatsapp:" + contactJID.String(), DisplayName: "Alice",
	}}
	groups := []HubGroup{{
		Platform: platformID, GroupID: "whatsapp:" + groupJID.String(), Name: "Group", MemberCount: 2,
	}}
	b.refreshDirectoryAvatars(contacts, groups)

	type wireEvent struct {
		Platform  string                   `json:"platform"`
		Event     string                   `json:"event"`
		Timestamp int64                    `json:"timestamp"`
		Data      []map[string]interface{} `json:"data"`
	}
	decodeEvent := func(envelope HubEnvelope) wireEvent {
		t.Helper()
		if envelope.Type != "event" {
			t.Fatalf("expected event envelope, got %q", envelope.Type)
		}
		raw, err := json.Marshal(envelope.Payload)
		if err != nil {
			t.Fatalf("marshal event: %v", err)
		}
		var event wireEvent
		if err := json.Unmarshal(raw, &event); err != nil {
			t.Fatalf("decode event: %v", err)
		}
		return event
	}

	contactEvent := decodeEvent(waitHubEnvelope(t, envelopes))
	if contactEvent.Event != "contacts.synced" || contactEvent.Platform != platformID ||
		len(contactEvent.Data) != 1 {
		t.Fatalf("unexpected first event: %+v", contactEvent)
	}
	if got := contactEvent.Data[0]["avatar_url"]; got != "/media/dir-av?token=signed-dir-avatar" {
		t.Fatalf("contacts.synced avatar_url = %#v, want signed URL", got)
	}
	if got := contactEvent.Data[0]["user_id"]; got != "whatsapp:"+contactJID.String() {
		t.Fatalf("contacts.synced user_id = %#v", got)
	}

	groupEvent := decodeEvent(waitHubEnvelope(t, envelopes))
	if groupEvent.Event != "groups.synced" || groupEvent.Platform != platformID ||
		len(groupEvent.Data) != 1 {
		t.Fatalf("unexpected second event: %+v", groupEvent)
	}
	if got := groupEvent.Data[0]["avatar_url"]; got != "/media/dir-av?token=signed-dir-avatar" {
		t.Fatalf("groups.synced avatar_url = %#v, want signed URL", got)
	}
	if got := groupEvent.Data[0]["group_id"]; got != "whatsapp:"+groupJID.String() {
		t.Fatalf("groups.synced group_id = %#v", got)
	}

	mu.Lock()
	defer mu.Unlock()
	if !requested[contactJID.String()] {
		t.Fatalf("contact JID %s was not queried for an avatar; requested=%v", contactJID, requested)
	}
	if !requested[groupJID.String()] {
		t.Fatalf("group JID %s was not queried for an avatar; requested=%v", groupJID, requested)
	}
	if uploads.Load() != 2 {
		t.Fatalf("directory avatar uploads = %d, want 2", uploads.Load())
	}
}

func TestAvatarURLForJIDDoesNotBlockOnColdCache(t *testing.T) {
	b, _ := newTestWSBridge(t, "http://127.0.0.1:1", "hub-secret")
	jid := types.NewJID("15550004444", types.DefaultUserServer)
	entered := make(chan struct{})
	release := make(chan struct{})
	var releaseOnce sync.Once
	unblock := func() { releaseOnce.Do(func() { close(release) }) }
	defer unblock()

	b.profilePictureInfo = func(ctx context.Context, jid types.JID) (*types.ProfilePictureInfo, error) {
		close(entered)
		<-release
		return nil, errors.New("simulated profile failure after release")
	}

	start := time.Now()
	if got := b.avatarURLForJID(jid); got != "" {
		t.Fatalf("cold cache returned %q, want empty URL", got)
	}
	if elapsed := time.Since(start); elapsed > time.Second {
		t.Fatalf("avatarURLForJID blocked %s on a cold cache", elapsed)
	}
	select {
	case <-entered:
	case <-time.After(3 * time.Second):
		t.Fatal("background avatar warm-up never started")
	}
	unblock()
	waitForCondition(t, 3*time.Second, "background avatar failure backoff", func() bool {
		_, refresh := b.lookupAvatar(jid)
		return !refresh
	})
}
