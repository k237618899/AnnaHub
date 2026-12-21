package main

import (
	"container/list"
	"context"
	"encoding/json"
	"errors"
	"strings"
	"sync"

	"go.mau.fi/whatsmeow"
	"go.mau.fi/whatsmeow/proto/waE2E"
	"go.mau.fi/whatsmeow/types"
	"google.golang.org/protobuf/proto"
)

const (
	historyMediaResourcePrefix = "whatsapp-history:"
	// The cache retains message protobufs (not decrypted bytes). These limits
	// bound retained metadata for old history; evicted entries remain on disk in
	// the Hub only if their media was already downloaded.
	defaultHistoryMediaCacheBytes = 32 << 20
	defaultHistoryMediaMaxEntries = 4096
	historyMediaEntryOverhead     = 256
)

// newHistoryMediaResourceID returns the opaque resource id stored in a
// historical HubSegment.file_id and later passed to media.resolve as
// resource_id. It is self-describing so callers do not need a second lookup
// table to know which message the id identifies.
func newHistoryMediaResourceID(chatJID types.JID, messageID types.MessageID) string {
	if chatJID.IsEmpty() || messageID == "" {
		return ""
	}
	return historyMediaResourcePrefix + chatJID.ToNonAD().String() + ":" + string(messageID)
}

type downloadableMediaSpec struct {
	message  whatsmeow.DownloadableMessage
	fileName string
	mimeType string
}

func downloadableMediaFromMessage(msg *waE2E.Message) (downloadableMediaSpec, bool) {
	if msg == nil {
		return downloadableMediaSpec{}, false
	}
	switch {
	case msg.GetImageMessage() != nil:
		img := msg.GetImageMessage()
		return downloadableMediaSpec{message: img, fileName: "image.jpg", mimeType: img.GetMimetype()}, true
	case msg.GetVideoMessage() != nil:
		vid := msg.GetVideoMessage()
		return downloadableMediaSpec{message: vid, fileName: "video.mp4", mimeType: vid.GetMimetype()}, true
	case msg.GetAudioMessage() != nil:
		aud := msg.GetAudioMessage()
		return downloadableMediaSpec{message: aud, fileName: "voice.ogg", mimeType: aud.GetMimetype()}, true
	case msg.GetDocumentMessage() != nil:
		doc := msg.GetDocumentMessage()
		fileName := doc.GetFileName()
		if fileName == "" {
			fileName = "document.bin"
		}
		return downloadableMediaSpec{message: doc, fileName: fileName, mimeType: doc.GetMimetype()}, true
	case msg.GetStickerMessage() != nil:
		stk := msg.GetStickerMessage()
		return downloadableMediaSpec{message: stk, fileName: "sticker.webp", mimeType: stk.GetMimetype()}, true
	default:
		return downloadableMediaSpec{}, false
	}
}

type historyMediaEntry struct {
	resourceID string
	message    *waE2E.Message
	resolved   string
	size       int64
}

type historyMediaSnapshot struct {
	message  *waE2E.Message
	resolved string
}

// historyMediaCache is a byte-bounded LRU. Keys are resource ids and values are
// raw history message protobufs, which contain the media keys and direct paths
// required by whatsmeow.Client.Download.
type historyMediaCache struct {
	mu         sync.Mutex
	maxBytes   int64
	maxEntries int
	bytes      int64
	order      *list.List
	entries    map[string]*list.Element
}

func newHistoryMediaCache(maxBytes int64, maxEntries int) *historyMediaCache {
	if maxBytes < 0 {
		maxBytes = 0
	}
	if maxEntries < 0 {
		maxEntries = 0
	}
	return &historyMediaCache{
		maxBytes:   maxBytes,
		maxEntries: maxEntries,
		order:      list.New(),
		entries:    make(map[string]*list.Element),
	}
}

func (c *historyMediaCache) put(resourceID string, msg *waE2E.Message) bool {
	if c == nil || resourceID == "" || msg == nil || c.maxBytes <= 0 || c.maxEntries <= 0 {
		return false
	}
	if _, ok := downloadableMediaFromMessage(msg); !ok {
		return false
	}
	size := int64(proto.Size(msg)) + int64(len(resourceID)) + historyMediaEntryOverhead
	if size > c.maxBytes {
		return false
	}

	c.mu.Lock()
	defer c.mu.Unlock()
	resolved := ""
	if existing, ok := c.entries[resourceID]; ok {
		old := existing.Value.(*historyMediaEntry)
		resolved = old.resolved
		c.bytes -= old.size
		c.order.Remove(existing)
		delete(c.entries, resourceID)
	}
	entry := &historyMediaEntry{
		resourceID: resourceID,
		message:    msg,
		resolved:   resolved,
		size:       size,
	}
	element := c.order.PushFront(entry)
	c.entries[resourceID] = element
	c.bytes += size
	for c.order.Len() > c.maxEntries || c.bytes > c.maxBytes {
		back := c.order.Back()
		if back == nil {
			break
		}
		evicted := back.Value.(*historyMediaEntry)
		c.order.Remove(back)
		delete(c.entries, evicted.resourceID)
		c.bytes -= evicted.size
	}
	_, kept := c.entries[resourceID]
	return kept
}

// get touches the entry so it becomes most-recently-used and returns immutable
// snapshots of its message and cached uploaded URL.
func (c *historyMediaCache) get(resourceID string) (historyMediaSnapshot, bool) {
	if c == nil || resourceID == "" {
		return historyMediaSnapshot{}, false
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	element, ok := c.entries[resourceID]
	if !ok {
		return historyMediaSnapshot{}, false
	}
	entry := element.Value.(*historyMediaEntry)
	c.order.MoveToFront(element)
	return historyMediaSnapshot{message: entry.message, resolved: entry.resolved}, true
}

func (c *historyMediaCache) setResolvedURL(resourceID, url string) {
	if c == nil || resourceID == "" || url == "" {
		return
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if element, ok := c.entries[resourceID]; ok {
		element.Value.(*historyMediaEntry).resolved = url
	}
}

func (c *historyMediaCache) len() int {
	if c == nil {
		return 0
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	return len(c.entries)
}

func (c *historyMediaCache) bytesUsed() int64 {
	if c == nil {
		return 0
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.bytes
}

func (b *Bridge) cacheHistoryMedia(chatJID types.JID, messageID types.MessageID, msg *waE2E.Message) bool {
	resourceID := newHistoryMediaResourceID(chatJID, messageID)
	if resourceID == "" || b.historyMedia == nil {
		return false
	}
	return b.historyMedia.put(resourceID, msg)
}

func (b *Bridge) downloadHistoryMedia(ctx context.Context, dm whatsmeow.DownloadableMessage) ([]byte, error) {
	if b.downloadMedia != nil {
		return b.downloadMedia(ctx, dm)
	}
	if b.client == nil {
		return nil, errors.New("WhatsApp client is not available")
	}
	return b.client.Download(ctx, dm)
}

// handleMediaResolve serves Hub actions "media.resolve". It expects
// {"resource_id":"whatsapp-history:<chat-jid>:<message-id>"} (also accepting
// "file"/"file_id" for compatibility) and answers {"url":"/media/<id>?token=..."}.
func (b *Bridge) handleMediaResolve(ctx context.Context, call CallRequest) {
	var params struct {
		ResourceID string `json:"resource_id"`
		File       string `json:"file"`
		FileID     string `json:"file_id"`
	}
	if len(call.Params) > 0 {
		if err := json.Unmarshal(call.Params, &params); err != nil {
			b.respond(call.ID, false, nil, "invalid media.resolve params: "+err.Error())
			return
		}
	}
	resourceID := strings.TrimSpace(params.ResourceID)
	if resourceID == "" {
		resourceID = strings.TrimSpace(params.File)
	}
	if resourceID == "" {
		resourceID = strings.TrimSpace(params.FileID)
	}
	if resourceID == "" {
		b.respond(call.ID, false, nil, "media.resolve requires resource_id")
		return
	}
	if !strings.HasPrefix(resourceID, historyMediaResourcePrefix) {
		b.respond(call.ID, false, nil, "unsupported media resource_id: only cached historical WhatsApp media can be resolved")
		return
	}
	if b.historyMedia == nil {
		b.respond(call.ID, false, nil, "historical media is no longer available (cache miss)")
		return
	}
	snapshot, ok := b.historyMedia.get(resourceID)
	if !ok {
		b.respond(call.ID, false, nil, "historical media is no longer available (cache miss or evicted)")
		return
	}
	if snapshot.resolved != "" {
		b.respond(call.ID, true, map[string]string{"url": snapshot.resolved}, "")
		return
	}
	spec, ok := downloadableMediaFromMessage(snapshot.message)
	if !ok {
		b.respond(call.ID, false, nil, "cached history message has no downloadable media")
		return
	}
	data, err := b.downloadHistoryMedia(ctx, spec.message)
	if err != nil {
		b.respond(call.ID, false, nil, "history media download failed: "+err.Error())
		return
	}
	if len(data) == 0 {
		b.respond(call.ID, false, nil, "history media download returned no data")
		return
	}
	url, err := b.uploadToHubMedia(ctx, data, spec.fileName, spec.mimeType)
	if err != nil {
		b.respond(call.ID, false, nil, "history media upload failed: "+err.Error())
		return
	}
	b.historyMedia.setResolvedURL(resourceID, url)
	b.respond(call.ID, true, map[string]string{"url": url}, "")
}
