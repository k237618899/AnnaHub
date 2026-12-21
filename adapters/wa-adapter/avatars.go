package main

import (
	"context"
	"errors"
	"fmt"
	"io"
	"log"
	"mime"
	"net/http"
	"strings"
	"sync"
	"time"

	"go.mau.fi/whatsmeow"
	"go.mau.fi/whatsmeow/types"
)

const (
	avatarCacheTTL        = 6 * time.Hour
	avatarFailureBackoff  = 10 * time.Minute
	avatarFetchTimeout    = 10 * time.Second
	avatarFetchWorkers    = 8
	avatarCacheMaxEntries = 4096
	maxAvatarBytes        = 8 << 20
)

type avatarCacheEntry struct {
	url         string
	fetchedAt   time.Time
	failedUntil time.Time
}

type avatarFlight struct {
	done      chan struct{}
	url       string
	refreshed bool
}

func avatarCacheKey(jid types.JID) string {
	if jid.IsEmpty() {
		return ""
	}
	return jid.ToNonAD().String()
}

// lookupAvatarLocked reports the best URL currently available and whether a
// background refresh is due. Callers must hold b.avatarMu.
func (b *Bridge) lookupAvatarLocked(jid types.JID, now time.Time) (string, bool) {
	key := avatarCacheKey(jid)
	if key == "" || b.avatars == nil {
		return "", key != ""
	}
	entry, ok := b.avatars[key]
	if !ok {
		return "", true
	}
	if entry.url != "" && now.Sub(entry.fetchedAt) < avatarCacheTTL {
		return entry.url, false
	}
	if now.Before(entry.failedUntil) {
		return entry.url, false
	}
	return entry.url, true
}

func (b *Bridge) lookupAvatar(jid types.JID) (string, bool) {
	b.avatarMu.Lock()
	defer b.avatarMu.Unlock()
	return b.lookupAvatarLocked(jid, time.Now())
}

// cachedAvatarURL never performs network I/O.
func (b *Bridge) cachedAvatarURL(jid types.JID) string {
	key := avatarCacheKey(jid)
	if key == "" {
		return ""
	}
	b.avatarMu.Lock()
	defer b.avatarMu.Unlock()
	return b.avatars[key].url
}

// avatarURLForJID returns a cached URL immediately and warms the cache in the
// background on a miss. It is safe to call from message conversion and never
// blocks on WhatsApp or the Hub.
func (b *Bridge) avatarURLForJID(jid types.JID) string {
	key := avatarCacheKey(jid)
	if key == "" {
		return ""
	}
	b.avatarMu.Lock()
	url, refresh := b.lookupAvatarLocked(jid, time.Now())
	b.avatarMu.Unlock()
	if refresh {
		go b.fetchAvatarShared(context.Background(), jid)
	}
	return url
}

func (b *Bridge) storeAvatar(jid types.JID, mediaURL string) {
	key := avatarCacheKey(jid)
	if key == "" || mediaURL == "" {
		return
	}
	now := time.Now()
	b.avatarMu.Lock()
	defer b.avatarMu.Unlock()
	if b.avatars == nil {
		b.avatars = make(map[string]avatarCacheEntry)
	}
	entry := b.avatars[key]
	entry.url = mediaURL
	entry.fetchedAt = now
	entry.failedUntil = time.Time{}
	b.avatars[key] = entry
	b.evictAvatarsLocked(now)
}

func (b *Bridge) markAvatarFailure(jid types.JID) {
	key := avatarCacheKey(jid)
	if key == "" {
		return
	}
	now := time.Now()
	b.avatarMu.Lock()
	defer b.avatarMu.Unlock()
	if b.avatars == nil {
		b.avatars = make(map[string]avatarCacheEntry)
	}
	entry := b.avatars[key]
	entry.failedUntil = now.Add(avatarFailureBackoff)
	b.avatars[key] = entry
	b.evictAvatarsLocked(now)
}

func (b *Bridge) evictAvatarsLocked(now time.Time) {
	if len(b.avatars) <= avatarCacheMaxEntries {
		return
	}
	// Prefer evicting expired entries first, then arbitrary entries. The cache
	// is only an optimisation; eviction never prevents a later on-demand fetch.
	for key, entry := range b.avatars {
		if len(b.avatars) <= avatarCacheMaxEntries {
			break
		}
		expired := entry.url == "" || now.Sub(entry.fetchedAt) >= avatarCacheTTL
		if expired && !now.Before(entry.failedUntil) {
			delete(b.avatars, key)
		}
	}
	for key := range b.avatars {
		if len(b.avatars) <= avatarCacheMaxEntries {
			break
		}
		delete(b.avatars, key)
	}
}

// fetchAvatarShared deduplicates concurrent refreshes for the same JID. The
// boolean result is true only when this flight downloaded and uploaded a new
// avatar, so directory sync can avoid emitting unchanged snapshots.
func (b *Bridge) fetchAvatarShared(ctx context.Context, jid types.JID) (string, bool) {
	key := avatarCacheKey(jid)
	if key == "" {
		return "", false
	}
	b.avatarMu.Lock()
	if b.avatars == nil {
		b.avatars = make(map[string]avatarCacheEntry)
	}
	if b.avatarInFlight == nil {
		b.avatarInFlight = make(map[string]*avatarFlight)
	}
	if url, refresh := b.lookupAvatarLocked(jid, time.Now()); !refresh {
		b.avatarMu.Unlock()
		return url, false
	}
	if flight, ok := b.avatarInFlight[key]; ok {
		b.avatarMu.Unlock()
		select {
		case <-flight.done:
			return flight.url, flight.refreshed
		case <-ctx.Done():
			return b.cachedAvatarURL(jid), false
		}
	}
	flight := &avatarFlight{done: make(chan struct{})}
	b.avatarInFlight[key] = flight
	b.avatarMu.Unlock()

	url, refreshed := b.doFetchAvatar(jid)

	b.avatarMu.Lock()
	flight.url = url
	flight.refreshed = refreshed
	if b.avatarInFlight[key] == flight {
		delete(b.avatarInFlight, key)
	}
	close(flight.done)
	b.avatarMu.Unlock()
	return url, refreshed
}

func (b *Bridge) avatarContext() (context.Context, context.CancelFunc) {
	parent := b.appCtx
	if parent == nil {
		parent = context.Background()
	}
	return context.WithTimeout(parent, avatarFetchTimeout)
}

// doFetchAvatar uses GetProfilePictureInfo to resolve the avatar URL and a
// plain HTTP GET to fetch it. In the pinned whatsmeow version
// types.ProfilePictureInfo is not a whatsmeow.DownloadableMessage; its URL is
// documented as directly downloadable with a simple HTTP request.
func (b *Bridge) doFetchAvatar(jid types.JID) (string, bool) {
	// A fresh cache entry satisfies the lookup without contacting WhatsApp or
	// uploading the same image again. Stale entries and negative backoff
	// entries still report refresh=true here so callers can run a fetch.
	if url, refresh := b.lookupAvatar(jid); !refresh {
		return url, false
	}
	ctx, cancel := b.avatarContext()
	defer cancel()

	var (
		info *types.ProfilePictureInfo
		err  error
	)
	target := jid.ToNonAD()
	switch {
	case b.profilePictureInfo != nil:
		info, err = b.profilePictureInfo(ctx, target)
	case b.client != nil:
		info, err = b.client.GetProfilePictureInfo(ctx, target, nil)
	default:
		err = errors.New("WhatsApp client is not available")
	}
	if err != nil {
		if !errors.Is(err, whatsmeow.ErrProfilePictureUnauthorized) && !errors.Is(err, whatsmeow.ErrProfilePictureNotSet) {
			log.Printf("[WA] avatar lookup failed for %s: %v", jid.ToNonAD(), err)
		}
		b.markAvatarFailure(jid)
		return b.cachedAvatarURL(jid), false
	}
	if info == nil || strings.TrimSpace(info.URL) == "" {
		b.markAvatarFailure(jid)
		return b.cachedAvatarURL(jid), false
	}

	data, mimeType, err := b.downloadAvatarImage(ctx, info.URL)
	if err != nil {
		log.Printf("[WA] avatar download failed for %s: %v", jid.ToNonAD(), err)
		b.markAvatarFailure(jid)
		return b.cachedAvatarURL(jid), false
	}
	mediaURL, err := b.uploadToHubMedia(ctx, data, "avatar"+avatarExtension(mimeType), mimeType)
	if err != nil {
		log.Printf("[WA] avatar upload failed for %s: %v", jid.ToNonAD(), err)
		b.markAvatarFailure(jid)
		return b.cachedAvatarURL(jid), false
	}
	b.storeAvatar(jid, mediaURL)
	return mediaURL, true
}

func (b *Bridge) downloadAvatarImage(ctx context.Context, rawURL string) ([]byte, string, error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, rawURL, nil)
	if err != nil {
		return nil, "", err
	}
	httpClient := b.httpClient
	if httpClient == nil {
		httpClient = http.DefaultClient
	}
	resp, err := httpClient.Do(req)
	if err != nil {
		return nil, "", err
	}
	defer resp.Body.Close()
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return nil, "", fmt.Errorf("avatar HTTP %d", resp.StatusCode)
	}
	data, err := io.ReadAll(io.LimitReader(resp.Body, maxAvatarBytes+1))
	if err != nil {
		return nil, "", err
	}
	if len(data) == 0 {
		return nil, "", errors.New("avatar response is empty")
	}
	if len(data) > maxAvatarBytes {
		return nil, "", fmt.Errorf("avatar exceeds %d bytes", maxAvatarBytes)
	}
	mimeType := avatarImageMimeType(resp.Header.Get("Content-Type"), data)
	if mimeType == "" {
		return nil, "", fmt.Errorf("avatar response is not a supported raster image (content-type %q)", resp.Header.Get("Content-Type"))
	}
	return data, mimeType, nil
}

func isSupportedAvatarMime(mediaType string) bool {
	switch strings.ToLower(strings.TrimSpace(mediaType)) {
	case "image/jpeg", "image/jpg", "image/png", "image/webp", "image/gif", "image/bmp":
		return true
	default:
		return false
	}
}

func avatarImageMimeType(header string, data []byte) string {
	if mediaType, _, err := mime.ParseMediaType(header); err == nil && isSupportedAvatarMime(mediaType) {
		return strings.ToLower(mediaType)
	}
	detected := http.DetectContentType(data)
	if mediaType, _, err := mime.ParseMediaType(detected); err == nil && isSupportedAvatarMime(mediaType) {
		return strings.ToLower(mediaType)
	}
	return ""
}

func avatarExtension(mimeType string) string {
	switch strings.ToLower(strings.TrimSpace(mimeType)) {
	case "image/jpeg", "image/jpg":
		return ".jpg"
	case "image/png":
		return ".png"
	case "image/webp":
		return ".webp"
	case "image/gif":
		return ".gif"
	case "image/bmp":
		return ".bmp"
	default:
		return ".img"
	}
}

func (b *Bridge) refreshAvatarSet(jids []types.JID) bool {
	unique := make([]types.JID, 0, len(jids))
	seen := make(map[string]struct{}, len(jids))
	for _, jid := range jids {
		key := avatarCacheKey(jid)
		if key == "" {
			continue
		}
		if _, ok := seen[key]; ok {
			continue
		}
		seen[key] = struct{}{}
		if _, refresh := b.lookupAvatar(jid); !refresh {
			continue
		}
		unique = append(unique, jid.ToNonAD())
	}
	if len(unique) == 0 {
		return false
	}

	sem := make(chan struct{}, avatarFetchWorkers)
	var wg sync.WaitGroup
	var mu sync.Mutex
	changed := false
	for _, jid := range unique {
		wg.Add(1)
		sem <- struct{}{}
		go func(j types.JID) {
			defer wg.Done()
			defer func() { <-sem }()
			_, refreshed := b.fetchAvatarShared(context.Background(), j)
			if refreshed {
				mu.Lock()
				changed = true
				mu.Unlock()
			}
		}(jid)
	}
	wg.Wait()
	return changed
}

// refreshDirectoryAvatars runs off the directory sync path. On success it
// re-emits the same DTO snapshots with cached avatar URLs filled in.
func (b *Bridge) refreshDirectoryAvatars(contacts []HubContact, groups []HubGroup) {
	contactJIDs := make([]types.JID, 0, len(contacts))
	for _, contact := range contacts {
		if jid, err := types.ParseJID(stripPrefix(contact.UserID)); err == nil {
			contactJIDs = append(contactJIDs, jid)
		}
	}
	groupJIDs := make([]types.JID, 0, len(groups))
	for _, group := range groups {
		if jid, err := types.ParseJID(stripPrefix(group.GroupID)); err == nil {
			groupJIDs = append(groupJIDs, jid)
		}
	}

	if len(contactJIDs) > 0 && b.refreshAvatarSet(contactJIDs) {
		updated := append([]HubContact(nil), contacts...)
		for i := range updated {
			if jid, err := types.ParseJID(stripPrefix(updated[i].UserID)); err == nil {
				updated[i].AvatarUrl = b.cachedAvatarURL(jid)
			}
		}
		b.emitEvent("contacts.synced", time.Now().UnixMilli(), updated)
	}
	if len(groupJIDs) > 0 && b.refreshAvatarSet(groupJIDs) {
		updated := append([]HubGroup(nil), groups...)
		for i := range updated {
			if jid, err := types.ParseJID(stripPrefix(updated[i].GroupID)); err == nil {
				updated[i].AvatarUrl = b.cachedAvatarURL(jid)
			}
		}
		b.emitEvent("groups.synced", time.Now().UnixMilli(), updated)
	}
}
