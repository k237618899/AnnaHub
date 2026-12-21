package main

import (
	"bytes"
	"context"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"io"
	"log"
	"mime"
	"mime/multipart"
	"net/http"
	"net/textproto"
	"net/url"
	"os"
	"os/signal"
	"path"
	"path/filepath"
	"strings"
	"sync"
	"syscall"
	"time"

	"github.com/gorilla/websocket"
	_ "github.com/mattn/go-sqlite3"
	"github.com/skip2/go-qrcode"
	"go.mau.fi/whatsmeow"
	"go.mau.fi/whatsmeow/proto/waE2E"
	"go.mau.fi/whatsmeow/store/sqlstore"
	"go.mau.fi/whatsmeow/types"
	"go.mau.fi/whatsmeow/types/events"
	waLog "go.mau.fi/whatsmeow/util/log"
	"google.golang.org/protobuf/proto"
)

const platformID = "whatsapp"

type HubEnvelope struct {
	Type    string      `json:"type"`
	Payload interface{} `json:"payload"`
}

type RegisterPayload struct {
	Platform     string          `json:"platform"`
	DisplayName  string          `json:"display_name"`
	SelfID       string          `json:"self_id,omitempty"`
	SelfName     string          `json:"self_name,omitempty"`
	Capabilities HubCapabilities `json:"capabilities"`
}

type HubCapabilities struct {
	SupportsReply        bool `json:"supports_reply"`
	SupportsRecall       bool `json:"supports_recall"`
	SupportsMediaUpload  bool `json:"supports_media_upload"`
	SupportsReadReceipts bool `json:"supports_read_receipts"`
	SupportsHistory      bool `json:"supports_history"`
}

type EventPayload struct {
	Platform  string      `json:"platform"`
	Event     string      `json:"event"`
	Timestamp int64       `json:"timestamp"`
	Data      interface{} `json:"data"`
}

type CallRequest struct {
	ID     string          `json:"id"`
	Action string          `json:"action"`
	Params json.RawMessage `json:"params"`
}

type HubResponse struct {
	ID    string      `json:"id"`
	Ok    bool        `json:"ok"`
	Data  interface{} `json:"data,omitempty"`
	Error *string     `json:"error,omitempty"`
}

type HubSegment struct {
	Type       string `json:"type"`
	Text       string `json:"text,omitempty"`
	Url        string `json:"url,omitempty"`
	FileID     string `json:"file_id,omitempty"`
	FileName   string `json:"file_name,omitempty"`
	MimeType   string `json:"mime_type,omitempty"`
	FileSize   *int64 `json:"file_size,omitempty"`
	TargetID   string `json:"target_id,omitempty"`
	TargetName string `json:"target_name,omitempty"`
}

type HubMessage struct {
	Platform         string       `json:"platform"`
	ChatID           string       `json:"chat_id"`
	MessageID        string       `json:"message_id"`
	SenderID         string       `json:"sender_id"`
	SenderName       string       `json:"sender_name"`
	SenderAvatarUrl  string       `json:"sender_avatar_url,omitempty"`
	Timestamp        int64        `json:"timestamp"`
	ReplyToMessageID string       `json:"reply_to_message_id,omitempty"`
	IsOutgoing       bool         `json:"is_outgoing"`
	Segments         []HubSegment `json:"segments"`
}

type HubChat struct {
	Platform           string `json:"platform"`
	ChatID             string `json:"chat_id"`
	ChatType           string `json:"chat_type"`
	Title              string `json:"title"`
	AvatarUrl          string `json:"avatar_url,omitempty"`
	LastMessageID      string `json:"last_message_id,omitempty"`
	LastMessagePreview string `json:"last_message_preview,omitempty"`
	LastMessageTime    int64  `json:"last_message_time"`
}

type HubContact struct {
	Platform      string `json:"platform"`
	UserID        string `json:"user_id"`
	DisplayName   string `json:"display_name"`
	AvatarUrl     string `json:"avatar_url,omitempty"`
	CategoryName  string `json:"category_name,omitempty"`
	CategoryOrder int    `json:"category_order,omitempty"`
}

type HubGroup struct {
	Platform    string `json:"platform"`
	GroupID     string `json:"group_id"`
	Name        string `json:"name"`
	AvatarUrl   string `json:"avatar_url,omitempty"`
	MemberCount int    `json:"member_count,omitempty"`
}

type Bridge struct {
	wsURL        string
	httpBase     string
	adapterToken string
	client       *whatsmeow.Client
	httpClient   *http.Client

	connMu     sync.Mutex
	conn       *websocket.Conn
	statusMu   sync.RWMutex
	status     string
	qrDataURI  string
	groupNames map[string]string
	pushNames  map[string]string
	oldestMsg  map[string]types.MessageInfo

	histMu      sync.Mutex
	pendingHist map[string]*historyWaiter

	avatarMu           sync.Mutex
	avatars            map[string]avatarCacheEntry
	avatarInFlight     map[string]*avatarFlight
	profilePictureInfo func(ctx context.Context, jid types.JID) (*types.ProfilePictureInfo, error)
	downloadMedia      func(ctx context.Context, msg whatsmeow.DownloadableMessage) ([]byte, error)
	historyQuiet       time.Duration
	historyTimeout     time.Duration
	historyMedia       *historyMediaCache

	waMu     sync.Mutex
	waCancel context.CancelFunc
	appCtx   context.Context
}

func envOrDefault(key, def string) string {
	if v := strings.TrimSpace(os.Getenv(key)); v != "" {
		return v
	}
	return def
}

func main() {
	wsURL := envOrDefault("ANNAHUB_INTERNAL_WS", "ws://annahub:8080/internal/adapter")
	httpBase := strings.TrimRight(envOrDefault("ANNAHUB_HTTP_BASE", "http://annahub:8080"), "/")
	token := strings.TrimSpace(os.Getenv("ANNAHUB_ADAPTER_TOKEN"))
	dbPath := envOrDefault("WA_SESSION_DB", "/data/whatsapp/session.db")

	if err := os.MkdirAll(filepath.Dir(dbPath), 0o755); err != nil {
		log.Fatalf("[WA] failed creating session dir: %v", err)
	}

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	dbLog := waLog.Stdout("WA-DB", "WARN", true)
	dsn := fmt.Sprintf("file:%s?_foreign_keys=on", dbPath)
	container, err := sqlstore.New(ctx, "sqlite3", dsn, dbLog)
	if err != nil {
		log.Fatalf("[WA] failed opening sqlite store: %v", err)
	}

	deviceStore, err := container.GetFirstDevice(ctx)
	if err != nil {
		log.Fatalf("[WA] failed getting device store: %v", err)
	}

	clientLog := waLog.Stdout("WA", "INFO", true)
	client := whatsmeow.NewClient(deviceStore, clientLog)

	httpClient := &http.Client{
		Timeout: 60 * time.Second,
		CheckRedirect: func(req *http.Request, via []*http.Request) error {
			if len(via) >= 10 {
				return fmt.Errorf("stopped after 10 redirects")
			}
			prev := via[len(via)-1].URL
			if !strings.EqualFold(req.URL.Scheme, prev.Scheme) ||
				!strings.EqualFold(req.URL.Host, prev.Host) ||
				!strings.HasPrefix(req.URL.Path, "/media/") {
				req.Header.Del("X-Adapter-Token")
			}
			return nil
		},
	}

	bridge := &Bridge{
		wsURL:          wsURL,
		httpBase:       httpBase,
		adapterToken:   token,
		client:         client,
		httpClient:     httpClient,
		status:         "Connecting",
		groupNames:     make(map[string]string),
		pushNames:      make(map[string]string),
		oldestMsg:      make(map[string]types.MessageInfo),
		pendingHist:    make(map[string]*historyWaiter),
		avatars:        make(map[string]avatarCacheEntry),
		avatarInFlight: make(map[string]*avatarFlight),
		historyMedia:   newHistoryMediaCache(defaultHistoryMediaCacheBytes, defaultHistoryMediaMaxEntries),
		appCtx:         ctx,
	}

	client.AddEventHandler(bridge.handleWAEvent)

	go bridge.runHubLoop(ctx)
	bridge.restartWhatsApp()

	<-ctx.Done()
	log.Println("[WA] shutting down...")
	client.Disconnect()
}

func (b *Bridge) restartWhatsApp() {
	b.waMu.Lock()
	if b.waCancel != nil {
		b.waCancel()
		b.waCancel = nil
	}
	baseCtx := b.appCtx
	if baseCtx == nil {
		baseCtx = context.Background()
	}
	runCtx, cancel := context.WithCancel(baseCtx)
	b.waCancel = cancel
	b.waMu.Unlock()

	b.client.Disconnect()
	b.setStatus("Connecting", "")
	go b.startWhatsApp(runCtx)
}

func (b *Bridge) startWhatsApp(ctx context.Context) {
	if b.client.Store.ID == nil {
		b.setStatus("QrRequired", "")
		qrChan, err := b.client.GetQRChannel(ctx)
		if err != nil {
			log.Printf("[WA] GetQRChannel error: %v", err)
			b.setStatus("Error", "")
			return
		}
		if err := b.client.Connect(); err != nil {
			log.Printf("[WA] Connect error (QR mode): %v", err)
			b.setStatus("Error", "")
			return
		}
		for evt := range qrChan {
			if ctx.Err() != nil {
				return
			}
			switch evt.Event {
			case "code":
				dataURI := encodeQRDataURI(evt.Code)
				b.setStatus("QrRequired", dataURI)
				log.Println("[WA] QR code updated — open AnnaHub /setup and click QR on WhatsApp to scan.")
			case "success":
				b.setStatus("Connected", "")
				log.Println("[WA] QR pairing succeeded!")
			case "timeout":
				log.Println("[WA] QR code timed out; click Reconnect in AnnaHub /setup to generate a new QR.")
				b.setStatus("Disconnected", "")
			default:
				log.Printf("[WA] QR event: %s", evt.Event)
			}
		}
		return
	}

	if err := b.client.Connect(); err != nil {
		log.Printf("[WA] Connect error: %v", err)
		b.setStatus("Error", "")
	}
}

func encodeQRDataURI(code string) string {
	png, err := qrcode.Encode(code, qrcode.Medium, 256)
	if err != nil {
		return code
	}
	return "data:image/png;base64," + base64.StdEncoding.EncodeToString(png)
}

func (b *Bridge) runHubLoop(ctx context.Context) {
	for {
		if ctx.Err() != nil {
			return
		}
		if err := b.connectAndServeHub(ctx); err != nil && ctx.Err() == nil {
			log.Printf("[WA] Hub WS disconnected: %v (retrying in 3s)", err)
		}
		select {
		case <-ctx.Done():
			return
		case <-time.After(3 * time.Second):
		}
	}
}

func (b *Bridge) connectAndServeHub(ctx context.Context) error {
	headers := http.Header{}
	if b.adapterToken != "" {
		headers.Set("X-Adapter-Token", b.adapterToken)
	}

	dialer := websocket.Dialer{HandshakeTimeout: 10 * time.Second}
	conn, _, err := dialer.DialContext(ctx, b.wsURL, headers)
	if err != nil {
		return err
	}
	defer func() {
		b.connMu.Lock()
		b.conn = nil
		b.connMu.Unlock()
		_ = conn.Close()
	}()

	b.connMu.Lock()
	b.conn = conn
	b.connMu.Unlock()

	reg := RegisterPayload{
		Platform:    platformID,
		DisplayName: "WhatsApp",
		SelfID:      b.selfID(),
		SelfName:    b.selfName(),
		Capabilities: HubCapabilities{
			SupportsReply:        true,
			SupportsRecall:       true,
			SupportsMediaUpload:  true,
			SupportsReadReceipts: true,
			SupportsHistory:      true,
		},
	}
	if err := b.sendJSON(HubEnvelope{Type: "register", Payload: reg}); err != nil {
		return err
	}

	b.statusMu.RLock()
	curStatus, curQR := b.status, b.qrDataURI
	b.statusMu.RUnlock()
	b.emitStatus(curStatus, curQR)

	if b.client.IsLoggedIn() && b.client.IsConnected() {
		go b.syncDirectory(ctx)
	}

	for {
		_, data, err := conn.ReadMessage()
		if err != nil {
			return err
		}
		var call CallRequest
		if err := json.Unmarshal(data, &call); err != nil || call.ID == "" {
			continue
		}
		go b.handleCall(ctx, call)
	}
}

func (b *Bridge) selfID() string {
	if b.client.Store.ID == nil {
		return ""
	}
	return "whatsapp:" + b.client.Store.ID.ToNonAD().String()
}

func (b *Bridge) selfName() string {
	return b.client.Store.PushName
}

func (b *Bridge) setStatus(status, qr string) {
	b.statusMu.Lock()
	b.status = status
	b.qrDataURI = qr
	b.statusMu.Unlock()
	b.emitStatus(status, qr)
}

func (b *Bridge) emitStatus(status, qr string) {
	data := map[string]interface{}{
		"status":  status,
		"qr_code": qr,
	}
	if sid := b.selfID(); sid != "" {
		data["self_id"] = sid
	}
	if sname := b.selfName(); sname != "" {
		data["self_name"] = sname
	}
	b.emitEvent("platform.status", time.Now().UnixMilli(), data)
}

func (b *Bridge) sendJSON(v interface{}) error {
	b.connMu.Lock()
	defer b.connMu.Unlock()
	if b.conn == nil {
		return fmt.Errorf("hub websocket not connected")
	}
	return b.conn.WriteJSON(v)
}

func (b *Bridge) emitEvent(event string, tsMs int64, data interface{}) {
	_ = b.sendJSON(HubEnvelope{
		Type: "event",
		Payload: EventPayload{
			Platform:  platformID,
			Event:     event,
			Timestamp: tsMs,
			Data:      data,
		},
	})
}

func (b *Bridge) respond(id string, ok bool, data interface{}, errMsg string) {
	resp := HubResponse{ID: id, Ok: ok, Data: data}
	if !ok && errMsg != "" {
		resp.Error = &errMsg
	}
	_ = b.sendJSON(HubEnvelope{Type: "response", Payload: resp})
}

func (b *Bridge) handleWAEvent(rawEvt interface{}) {
	ctx := context.Background()
	switch evt := rawEvt.(type) {
	case *events.Connected:
		log.Printf("[WA] Connected as %s (%s)", b.selfName(), b.selfID())
		b.setStatus("Connected", "")
		go b.syncDirectory(ctx)

	case *events.Disconnected:
		log.Println("[WA] Disconnected")
		b.setStatus("Disconnected", "")

	case *events.LoggedOut:
		log.Printf("[WA] Logged out (reason=%v)", evt.Reason)
		b.setStatus("QrRequired", "")

	case *events.PushNameSetting:
		b.emitStatus("Connected", "")

	case *events.OfflineSyncCompleted:
		go b.syncDirectory(ctx)

	case *events.Message:
		if evt.Info.PushName != "" && !evt.Info.IsFromMe {
			b.rememberPushName(evt.Info.Sender, evt.Info.PushName)
		}
		b.recordOldestMessage(evt.Info)
		msg := b.convertMessage(ctx, evt.Info, evt.Message, false)
		if msg == nil {
			return
		}
		b.emitMessageAndChat(msg, evt.Info.Chat)

	case *events.HistorySync:
		if evt.Data == nil {
			return
		}
		syncType := evt.Data.GetSyncType().String()
		for _, pn := range evt.Data.GetPushnames() {
			id := strings.TrimSpace(pn.GetID())
			name := strings.TrimSpace(pn.GetPushname())
			if id != "" && name != "" {
				if j, err := types.ParseJID(id); err == nil {
					b.rememberPushName(j, name)
				} else {
					b.statusMu.Lock()
					b.pushNames[id] = name
					b.statusMu.Unlock()
				}
			}
		}
		for _, conv := range evt.Data.GetConversations() {
			chatJIDStr := conv.GetID()
			if chatJIDStr == "" || strings.Contains(chatJIDStr, "status@broadcast") {
				continue
			}
			chatJID, err := types.ParseJID(chatJIDStr)
			if err != nil {
				continue
			}
			hubChatID := "whatsapp:" + chatJID.ToNonAD().String()
			isGroup := chatJID.Server == types.GroupServer
			chatTitle := strings.TrimSpace(conv.GetName())
			var latest *HubMessage
			batch := make([]*HubMessage, 0, len(conv.GetMessages()))
			for _, hmsg := range conv.GetMessages() {
				webMsg := hmsg.GetMessage()
				if webMsg == nil || webMsg.GetMessage() == nil {
					continue
				}
				key := webMsg.GetKey()
				senderJID := chatJID
				if p := key.GetParticipant(); p != "" {
					if pj, err := types.ParseJID(p); err == nil {
						senderJID = pj
					}
				} else if key.GetFromMe() && b.client != nil && b.client.Store != nil && b.client.Store.ID != nil {
					senderJID = b.client.Store.ID.ToNonAD()
				}
				ts := time.Unix(int64(webMsg.GetMessageTimestamp()), 0)
				if pn := strings.TrimSpace(webMsg.GetPushName()); pn != "" && !key.GetFromMe() {
					b.rememberPushName(senderJID, pn)
				}
				info := types.MessageInfo{
					MessageSource: types.MessageSource{
						Chat:     chatJID,
						Sender:   senderJID,
						IsFromMe: key.GetFromMe(),
						IsGroup:  isGroup,
					},
					ID:        types.MessageID(key.GetID()),
					Timestamp: ts,
					PushName:  webMsg.GetPushName(),
				}
				b.recordOldestMessage(info)
				skipMedia := time.Since(ts) > 24*time.Hour
				if skipMedia {
					// Old media is not downloaded eagerly. Retain the raw
					// message (keys/direct path) in a bounded in-memory cache
					// so media.resolve can fetch it later on demand.
					b.cacheHistoryMedia(chatJID, info.ID, webMsg.GetMessage())
				}
				converted := b.convertMessage(ctx, info, webMsg.GetMessage(), skipMedia)
				if converted == nil {
					continue
				}
				b.emitEvent("message.synced", converted.Timestamp, converted)
				batch = append(batch, converted)
				if latest == nil || converted.Timestamp >= latest.Timestamp {
					latest = converted
				}
			}
			onDemand := syncType == "ON_DEMAND"
			if onDemand {
				signal := historySignalForConversation(conv)
				// A fully completed sync (progress 100) is also a definitive
				// end marker even when no conversation-level flag is present.
				if evt.Data.GetProgress() >= 100 {
					signal.complete = true
				}
				b.notifyPendingHistory(hubChatID, batch, signal)
			}
			if len(batch) > 0 {
				log.Printf("[WA] HistorySync (%s) chat=%s msgs=%d", syncType, hubChatID, len(batch))
			}
			if latest != nil && syncType != "ON_DEMAND" {
				fallbackName := ""
				if !latest.IsOutgoing {
					fallbackName = latest.SenderName
				}
				title := b.resolveChatTitle(chatJID, chatTitle, fallbackName)
				b.emitEvent("chat.updated", latest.Timestamp, HubChat{
					Platform:           platformID,
					ChatID:             latest.ChatID,
					ChatType:           chatTypeOf(chatJID),
					Title:              title,
					AvatarUrl:          b.avatarURLForJID(chatJID),
					LastMessageID:      latest.MessageID,
					LastMessagePreview: previewOf(latest.Segments),
					LastMessageTime:    latest.Timestamp,
				})
			}
		}
		if syncType != "ON_DEMAND" {
			go b.syncDirectory(ctx)
		}
	}
}

func (b *Bridge) recordOldestMessage(info types.MessageInfo) {
	if info.ID == "" || info.Chat.IsEmpty() || info.Timestamp.IsZero() {
		return
	}
	hubChatID := "whatsapp:" + info.Chat.ToNonAD().String()
	b.histMu.Lock()
	defer b.histMu.Unlock()
	cur, exists := b.oldestMsg[hubChatID]
	if !exists || info.Timestamp.Before(cur.Timestamp) {
		b.oldestMsg[hubChatID] = info
	}
}

func (b *Bridge) rememberPushName(jid types.JID, name string) {
	name = strings.TrimSpace(name)
	if name == "" {
		return
	}
	clean := jid.ToNonAD()
	b.statusMu.Lock()
	b.pushNames[clean.String()] = name
	if clean.User != "" {
		b.pushNames[clean.User] = name
	}
	b.statusMu.Unlock()
}

func (b *Bridge) lookupPushName(jid types.JID) string {
	clean := jid.ToNonAD()
	b.statusMu.RLock()
	defer b.statusMu.RUnlock()
	if n := b.pushNames[clean.String()]; n != "" {
		return n
	}
	if clean.User != "" {
		if n := b.pushNames[clean.User]; n != "" {
			return n
		}
	}
	return ""
}

func (b *Bridge) resolveMentions(ctx context.Context, text string, ci *waE2E.ContextInfo) string {
	if text == "" || ci == nil || !strings.Contains(text, "@") {
		return text
	}
	for _, rawJID := range ci.GetMentionedJID() {
		j, err := types.ParseJID(rawJID)
		if err != nil || j.User == "" {
			continue
		}
		name := b.lookupPushName(j)
		if name == "" {
			if c, err := b.client.Store.Contacts.GetContact(ctx, j.ToNonAD()); err == nil && c.Found {
				if c.FullName != "" {
					name = c.FullName
				} else if c.PushName != "" {
					name = c.PushName
				}
			}
		}
		if name != "" {
			text = strings.ReplaceAll(text, "@"+j.User, "@"+name)
		}
	}
	return text
}

func (b *Bridge) emitMessageAndChat(msg *HubMessage, chatJID types.JID) {
	b.emitEvent("message.created", msg.Timestamp, msg)
	fallbackName := ""
	if !msg.IsOutgoing {
		fallbackName = msg.SenderName
	}
	title := b.resolveChatTitle(chatJID, "", fallbackName)
	preview := previewOf(msg.Segments)
	if chatJID.Server == types.GroupServer && msg.SenderName != "" && preview != "" {
		preview = msg.SenderName + ": " + preview
	}
	b.emitEvent("chat.updated", msg.Timestamp, HubChat{
		Platform:           platformID,
		ChatID:             msg.ChatID,
		ChatType:           chatTypeOf(chatJID),
		Title:              title,
		AvatarUrl:          b.avatarURLForJID(chatJID),
		LastMessageID:      msg.MessageID,
		LastMessagePreview: preview,
		LastMessageTime:    msg.Timestamp,
	})
}

func (b *Bridge) convertMessage(ctx context.Context, info types.MessageInfo, m *waE2E.Message, skipMediaDownload bool) *HubMessage {
	if m == nil || info.Chat.Server == types.BroadcastServer {
		return nil
	}

	segs := make([]HubSegment, 0, 2)
	replyTo := ""
	historyFileID := ""
	if skipMediaDownload {
		historyFileID = newHistoryMediaResourceID(info.Chat, info.ID)
	}

	switch {
	case m.GetConversation() != "":
		segs = append(segs, HubSegment{Type: "text", Text: m.GetConversation()})

	case m.GetExtendedTextMessage() != nil:
		ext := m.GetExtendedTextMessage()
		ci := ext.GetContextInfo()
		if ext.GetText() != "" {
			segs = append(segs, HubSegment{Type: "text", Text: b.resolveMentions(ctx, ext.GetText(), ci)})
		}
		if ci != nil && ci.GetStanzaID() != "" {
			replyTo = "whatsapp:" + ci.GetStanzaID()
		}

	case m.GetImageMessage() != nil:
		img := m.GetImageMessage()
		ci := img.GetContextInfo()
		if ci != nil && ci.GetStanzaID() != "" {
			replyTo = "whatsapp:" + ci.GetStanzaID()
		}
		url := ""
		if !skipMediaDownload {
			url = b.downloadAndUploadMedia(ctx, img, "image.jpg", img.GetMimetype())
		}
		segs = append(segs, HubSegment{Type: "image", Url: url, FileID: historyFileID, MimeType: img.GetMimetype(), Text: b.resolveMentions(ctx, img.GetCaption(), ci)})
		if img.GetCaption() != "" {
			segs = append(segs, HubSegment{Type: "text", Text: b.resolveMentions(ctx, img.GetCaption(), ci)})
		}

	case m.GetVideoMessage() != nil:
		vid := m.GetVideoMessage()
		ci := vid.GetContextInfo()
		if ci != nil && ci.GetStanzaID() != "" {
			replyTo = "whatsapp:" + ci.GetStanzaID()
		}
		url := ""
		if !skipMediaDownload {
			url = b.downloadAndUploadMedia(ctx, vid, "video.mp4", vid.GetMimetype())
		}
		segs = append(segs, HubSegment{Type: "video", Url: url, FileID: historyFileID, MimeType: vid.GetMimetype()})
		if vid.GetCaption() != "" {
			segs = append(segs, HubSegment{Type: "text", Text: b.resolveMentions(ctx, vid.GetCaption(), ci)})
		}

	case m.GetAudioMessage() != nil:
		aud := m.GetAudioMessage()
		url := ""
		if !skipMediaDownload {
			url = b.downloadAndUploadMedia(ctx, aud, "voice.ogg", aud.GetMimetype())
		}
		segs = append(segs, HubSegment{Type: "audio", Url: url, FileID: historyFileID, MimeType: aud.GetMimetype()})

	case m.GetDocumentMessage() != nil:
		doc := m.GetDocumentMessage()
		fn := doc.GetFileName()
		if fn == "" {
			fn = "document.bin"
		}
		url := ""
		if !skipMediaDownload {
			url = b.downloadAndUploadMedia(ctx, doc, fn, doc.GetMimetype())
		}
		var sz *int64
		if doc.FileLength != nil {
			v := int64(doc.GetFileLength())
			sz = &v
		}
		segs = append(segs, HubSegment{Type: "file", Url: url, FileID: historyFileID, FileName: fn, MimeType: doc.GetMimetype(), FileSize: sz})

	case m.GetStickerMessage() != nil:
		stk := m.GetStickerMessage()
		url := ""
		if !skipMediaDownload {
			url = b.downloadAndUploadMedia(ctx, stk, "sticker.webp", stk.GetMimetype())
		}
		segs = append(segs, HubSegment{Type: "image", Url: url, FileID: historyFileID, MimeType: stk.GetMimetype(), Text: "[Sticker]"})

	case m.GetLocationMessage() != nil:
		loc := m.GetLocationMessage()
		segs = append(segs, HubSegment{
			Type: "text",
			Text: fmt.Sprintf("[Location] %s (%.5f, %.5f)", loc.GetName(), loc.GetDegreesLatitude(), loc.GetDegreesLongitude()),
		})

	default:
		return nil
	}

	if len(segs) == 0 {
		return nil
	}

	chatJID := info.Chat.ToNonAD()
	senderJID := info.Sender.ToNonAD()
	senderName := strings.TrimSpace(info.PushName)
	if info.IsFromMe && senderName == "" {
		senderName = b.selfName()
	}
	if senderName == "" {
		if c, err := b.client.Store.Contacts.GetContact(ctx, senderJID); err == nil && c.Found {
			if c.FullName != "" {
				senderName = c.FullName
			} else if c.PushName != "" {
				senderName = c.PushName
			}
		}
	}
	if senderName == "" {
		senderName = senderJID.User
	}

	tsMs := info.Timestamp.UnixMilli()
	if tsMs <= 0 {
		tsMs = time.Now().UnixMilli()
	}

	return &HubMessage{
		Platform:         platformID,
		ChatID:           "whatsapp:" + chatJID.String(),
		MessageID:        "whatsapp:" + string(info.ID),
		SenderID:         "whatsapp:" + senderJID.String(),
		SenderName:       senderName,
		SenderAvatarUrl:  b.avatarURLForJID(senderJID),
		Timestamp:        tsMs,
		ReplyToMessageID: replyTo,
		IsOutgoing:       info.IsFromMe,
		Segments:         segs,
	}
}

func (b *Bridge) downloadAndUploadMedia(ctx context.Context, dm whatsmeow.DownloadableMessage, fileName, mimeType string) string {
	data, err := b.downloadHistoryMedia(ctx, dm)
	if err != nil || len(data) == 0 {
		log.Printf("[WA] media download failed (%s): %v", fileName, err)
		return ""
	}
	if strings.TrimSpace(mimeType) == "" {
		mimeType = http.DetectContentType(data)
	}
	url, err := b.uploadToHubMedia(ctx, data, fileName, mimeType)
	if err != nil {
		log.Printf("[WA] media upload to hub failed (%s): %v", fileName, err)
		return ""
	}
	return url
}

func (b *Bridge) uploadToHubMedia(ctx context.Context, data []byte, fileName, mimeType string) (string, error) {
	token := strings.TrimSpace(b.adapterToken)
	if token == "" {
		return "", fmt.Errorf("adapter token is not configured; refusing to upload media to Hub")
	}
	if len(data) == 0 {
		return "", fmt.Errorf("refusing to upload empty media to Hub")
	}
	if strings.TrimSpace(b.httpBase) == "" {
		return "", fmt.Errorf("Hub HTTP base URL is not configured")
	}
	cleanName, asciiName := sanitizeUploadFileName(fileName)
	contentType := normalizeUploadMimeType(mimeType, data)

	var body bytes.Buffer
	writer := multipart.NewWriter(&body)
	header := make(textproto.MIMEHeader)
	header.Set("Content-Disposition", fmt.Sprintf(
		`form-data; name="file"; filename="%s"; filename*=UTF-8''%s`,
		asciiName, encodeRFC5987(cleanName),
	))
	header.Set("Content-Type", contentType)
	part, err := writer.CreatePart(header)
	if err != nil {
		return "", err
	}
	if _, err := part.Write(data); err != nil {
		return "", err
	}
	if err := writer.Close(); err != nil {
		return "", err
	}

	req, err := http.NewRequestWithContext(ctx, http.MethodPost, b.httpBase+"/media/upload", &body)
	if err != nil {
		return "", err
	}
	req.Header.Set("Content-Type", writer.FormDataContentType())
	req.Header.Set("X-Adapter-Token", token)
	req.Header.Set("X-Mime-Type", contentType)

	resp, err := b.httpClient.Do(req)
	if err != nil {
		return "", err
	}
	defer resp.Body.Close()

	responseBody, readErr := io.ReadAll(io.LimitReader(resp.Body, 64<<10))
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		detail := uploadErrorDetail(responseBody)
		if detail != "" {
			return "", fmt.Errorf("hub /media/upload HTTP %d: %s", resp.StatusCode, detail)
		}
		return "", fmt.Errorf("hub /media/upload HTTP %d", resp.StatusCode)
	}
	if readErr != nil {
		return "", fmt.Errorf("read hub /media/upload response: %w", readErr)
	}

	var parsed struct {
		URL string `json:"url"`
	}
	if err := json.Unmarshal(responseBody, &parsed); err != nil {
		return "", fmt.Errorf("decode hub /media/upload response: %w", err)
	}
	if strings.TrimSpace(parsed.URL) == "" {
		return "", fmt.Errorf("hub /media/upload returned an empty media URL")
	}
	return parsed.URL, nil
}

// normalizeUploadMimeType uses the WhatsApp-declared type when it is valid and
// falls back to sniffing the downloaded bytes. The Hub ignores generic binary
// part types in favour of X-Mime-Type, so both values must agree.
func normalizeUploadMimeType(raw string, data []byte) string {
	raw = strings.TrimSpace(raw)
	if raw != "" {
		if mediaType, _, err := mime.ParseMediaType(raw); err == nil && mediaType != "" {
			return raw
		}
	}
	if len(data) > 0 {
		return http.DetectContentType(data)
	}
	return "application/octet-stream"
}

// sanitizeUploadFileName returns a clean Unicode name and an ASCII-only
// fallback for the legacy filename= parameter. Path separators, control
// characters and quotes are never sent in Content-Disposition.
func sanitizeUploadFileName(raw string) (clean, asciiFallback string) {
	raw = strings.ReplaceAll(raw, "\\", "/")
	name := path.Base(strings.TrimSpace(raw))
	if name == "" || name == "." || name == "/" {
		name = "upload.bin"
	}
	var cleanBuilder, fallbackBuilder strings.Builder
	for _, r := range name {
		if r == '"' || r == '\\' || r < 0x20 || r == 0x7f {
			continue
		}
		cleanBuilder.WriteRune(r)
		if r >= 0x20 && r <= 0x7e {
			fallbackBuilder.WriteRune(r)
		} else {
			fallbackBuilder.WriteByte('_')
		}
	}
	clean = strings.TrimSpace(cleanBuilder.String())
	asciiFallback = strings.TrimSpace(fallbackBuilder.String())
	if clean == "" || clean == "." || clean == ".." {
		clean = "upload.bin"
	}
	if asciiFallback == "" || asciiFallback == "." || asciiFallback == ".." {
		asciiFallback = "upload.bin"
	}
	return clean, asciiFallback
}

func encodeRFC5987(value string) string {
	// QueryEscape percent-encodes UTF-8 bytes; RFC 5987 requires %20 for space.
	return strings.ReplaceAll(url.QueryEscape(value), "+", "%20")
}

func uploadErrorDetail(body []byte) string {
	var apiErr struct {
		Error string `json:"error"`
	}
	detail := ""
	if json.Unmarshal(body, &apiErr) == nil && strings.TrimSpace(apiErr.Error) != "" {
		detail = strings.TrimSpace(apiErr.Error)
	} else {
		detail = strings.TrimSpace(string(body))
	}
	if runes := []rune(detail); len(runes) > 300 {
		detail = string(runes[:300]) + "…"
	}
	return detail
}

func (b *Bridge) resolveChatTitle(chatJID types.JID, explicitTitle, fallbackSender string) string {
	if explicitTitle != "" {
		return explicitTitle
	}
	if chatJID.Server == types.GroupServer {
		b.statusMu.RLock()
		name := b.groupNames[chatJID.String()]
		b.statusMu.RUnlock()
		if name != "" {
			return name
		}
		if info, err := b.client.GetGroupInfo(context.Background(), chatJID); err == nil && info != nil && info.Name != "" {
			b.statusMu.Lock()
			b.groupNames[chatJID.String()] = info.Name
			b.statusMu.Unlock()
			return info.Name
		}
		return chatJID.User
	}
	if c, err := b.client.Store.Contacts.GetContact(context.Background(), chatJID); err == nil && c.Found {
		if c.FullName != "" {
			return c.FullName
		}
		if c.PushName != "" {
			return c.PushName
		}
	}
	if pn := b.lookupPushName(chatJID); pn != "" {
		return pn
	}
	if fallbackSender != "" {
		return fallbackSender
	}
	return chatJID.User
}

func (b *Bridge) syncDirectory(ctx context.Context) {
	if !b.client.IsConnected() {
		return
	}

	seenUsers := make(map[string]HubContact)
	contactsMap, err := b.client.Store.Contacts.GetAllContacts(ctx)
	if err == nil {
		for jid, info := range contactsMap {
			if jid.Server == types.GroupServer || jid.Server == types.BroadcastServer {
				continue
			}
			name := info.FullName
			if name == "" {
				name = info.PushName
			}
			if name == "" {
				name = info.BusinessName
			}
			if name == "" {
				name = b.lookupPushName(jid)
			}
			if name == "" {
				name = jid.User
			}
			b.rememberPushName(jid, name)
			// Skip @lid aliases in the Friend List so contacts do not appear twice
			// alongside their canonical @s.whatsapp.net phone JID.
			if jid.Server != types.DefaultUserServer {
				continue
			}
			uid := "whatsapp:" + jid.ToNonAD().String()
			seenUsers[uid] = HubContact{
				Platform:      platformID,
				UserID:        uid,
				DisplayName:   name,
				AvatarUrl:     b.cachedAvatarURL(jid),
				CategoryName:  "WhatsApp",
				CategoryOrder: 500,
			}
		}
	}

	b.statusMu.RLock()
	for k, name := range b.pushNames {
		if !strings.HasSuffix(k, "@s.whatsapp.net") {
			continue
		}
		uid := "whatsapp:" + k
		if _, exists := seenUsers[uid]; !exists && name != "" {
			avatarURL := ""
			if jid, err := types.ParseJID(k); err == nil {
				avatarURL = b.cachedAvatarURL(jid)
			}
			seenUsers[uid] = HubContact{
				Platform:      platformID,
				UserID:        uid,
				DisplayName:   name,
				AvatarUrl:     avatarURL,
				CategoryName:  "WhatsApp",
				CategoryOrder: 500,
			}
		}
	}
	b.statusMu.RUnlock()

	contacts := make([]HubContact, 0, len(seenUsers))
	for _, c := range seenUsers {
		contacts = append(contacts, c)
	}
	if len(contacts) > 0 {
		b.emitEvent("contacts.synced", time.Now().UnixMilli(), contacts)
	}

	groups, err := b.client.GetJoinedGroups(ctx)
	hubGroups := make([]HubGroup, 0)
	if err == nil && len(groups) > 0 {
		b.statusMu.Lock()
		for _, g := range groups {
			b.groupNames[g.JID.String()] = g.Name
			hubGroups = append(hubGroups, HubGroup{
				Platform:    platformID,
				GroupID:     "whatsapp:" + g.JID.String(),
				Name:        g.Name,
				AvatarUrl:   b.cachedAvatarURL(g.JID),
				MemberCount: len(g.Participants),
			})
		}
		b.statusMu.Unlock()
		b.emitEvent("groups.synced", time.Now().UnixMilli(), hubGroups)
	}
	if len(contacts) > 0 || len(hubGroups) > 0 {
		go b.refreshDirectoryAvatars(contacts, hubGroups)
	}
}

func (b *Bridge) handleCall(ctx context.Context, call CallRequest) {
	switch call.Action {
	case "messages.send":
		b.handleSendMessage(ctx, call)
	case "messages.recall":
		b.handleRecall(ctx, call)
	case "chats.mark_read":
		b.handleMarkRead(ctx, call)
	case "directory.sync":
		b.syncDirectory(ctx)
		b.respond(call.ID, true, map[string]bool{"ok": true}, "")
	case "reconnect":
		log.Println("[WA] Reconnect requested by AnnaHub — restarting WhatsApp session / QR flow.")
		b.restartWhatsApp()
		b.respond(call.ID, true, map[string]bool{"ok": true}, "")
	case "messages.history":
		b.handleHistory(ctx, call)
	case "media.resolve":
		b.handleMediaResolve(ctx, call)
	case "logout":
		err := b.client.Logout(ctx)
		if err != nil {
			b.respond(call.ID, false, nil, err.Error())
			return
		}
		b.setStatus("QrRequired", "")
		b.respond(call.ID, true, map[string]bool{"ok": true}, "")
	default:
		b.respond(call.ID, false, nil, "unsupported sidecar action: "+call.Action)
	}
}

func (b *Bridge) handleSendMessage(ctx context.Context, call CallRequest) {
	var params struct {
		ChatID           string       `json:"chat_id"`
		Segments         []HubSegment `json:"segments"`
		ReplyToMessageID string       `json:"reply_to_message_id"`
		ClientMsgID      string       `json:"client_msg_id"`
	}
	if err := json.Unmarshal(call.Params, &params); err != nil {
		b.respond(call.ID, false, nil, "invalid params: "+err.Error())
		return
	}

	jid, err := types.ParseJID(stripPrefix(params.ChatID))
	if err != nil {
		b.respond(call.ID, false, nil, "invalid chat_id JID: "+err.Error())
		return
	}

	var textParts []string
	var sentID types.MessageID
	var sentTS time.Time

	for _, seg := range params.Segments {
		switch seg.Type {
		case "text":
			if seg.Text != "" {
				textParts = append(textParts, seg.Text)
			}
		case "image":
			data, mime, err := b.fetchOutgoingMediaBytes(ctx, seg)
			if err != nil {
				b.respond(call.ID, false, nil, "failed loading image: "+err.Error())
				return
			}
			uploaded, err := b.client.Upload(ctx, data, whatsmeow.MediaImage)
			if err != nil {
				b.respond(call.ID, false, nil, "whatsapp image upload failed: "+err.Error())
				return
			}
			if mime == "" {
				mime = http.DetectContentType(data)
			}
			msg := &waE2E.Message{
				ImageMessage: &waE2E.ImageMessage{
					URL:           proto.String(uploaded.URL),
					DirectPath:    proto.String(uploaded.DirectPath),
					MediaKey:      uploaded.MediaKey,
					Mimetype:      proto.String(mime),
					FileEncSHA256: uploaded.FileEncSHA256,
					FileSHA256:    uploaded.FileSHA256,
					FileLength:    proto.Uint64(uint64(len(data))),
					Caption:       proto.String(strings.Join(textParts, "")),
				},
			}
			textParts = nil
			resp, err := b.client.SendMessage(ctx, jid, msg)
			if err != nil {
				b.respond(call.ID, false, nil, err.Error())
				return
			}
			sentID, sentTS = resp.ID, resp.Timestamp
		case "audio":
			data, mime, err := b.fetchOutgoingMediaBytes(ctx, seg)
			if err != nil {
				b.respond(call.ID, false, nil, "failed loading audio: "+err.Error())
				return
			}
			uploaded, err := b.client.Upload(ctx, data, whatsmeow.MediaAudio)
			if err != nil {
				b.respond(call.ID, false, nil, "whatsapp audio upload failed: "+err.Error())
				return
			}
			if mime == "" {
				mime = "audio/ogg; codecs=opus"
			}
			msg := &waE2E.Message{
				AudioMessage: &waE2E.AudioMessage{
					URL:           proto.String(uploaded.URL),
					DirectPath:    proto.String(uploaded.DirectPath),
					MediaKey:      uploaded.MediaKey,
					Mimetype:      proto.String(mime),
					FileEncSHA256: uploaded.FileEncSHA256,
					FileSHA256:    uploaded.FileSHA256,
					FileLength:    proto.Uint64(uint64(len(data))),
				},
			}
			resp, err := b.client.SendMessage(ctx, jid, msg)
			if err != nil {
				b.respond(call.ID, false, nil, err.Error())
				return
			}
			sentID, sentTS = resp.ID, resp.Timestamp
		case "file", "video":
			data, mime, err := b.fetchOutgoingMediaBytes(ctx, seg)
			if err != nil {
				b.respond(call.ID, false, nil, "failed loading file: "+err.Error())
				return
			}
			mtype := whatsmeow.MediaDocument
			if seg.Type == "video" {
				mtype = whatsmeow.MediaVideo
			}
			uploaded, err := b.client.Upload(ctx, data, mtype)
			if err != nil {
				b.respond(call.ID, false, nil, "whatsapp upload failed: "+err.Error())
				return
			}
			if mime == "" {
				mime = http.DetectContentType(data)
			}
			var msg *waE2E.Message
			if seg.Type == "video" {
				msg = &waE2E.Message{
					VideoMessage: &waE2E.VideoMessage{
						URL:           proto.String(uploaded.URL),
						DirectPath:    proto.String(uploaded.DirectPath),
						MediaKey:      uploaded.MediaKey,
						Mimetype:      proto.String(mime),
						FileEncSHA256: uploaded.FileEncSHA256,
						FileSHA256:    uploaded.FileSHA256,
						FileLength:    proto.Uint64(uint64(len(data))),
					},
				}
			} else {
				fn := seg.FileName
				if fn == "" {
					fn = "file.bin"
				}
				msg = &waE2E.Message{
					DocumentMessage: &waE2E.DocumentMessage{
						URL:           proto.String(uploaded.URL),
						DirectPath:    proto.String(uploaded.DirectPath),
						MediaKey:      uploaded.MediaKey,
						Mimetype:      proto.String(mime),
						FileName:      proto.String(fn),
						FileEncSHA256: uploaded.FileEncSHA256,
						FileSHA256:    uploaded.FileSHA256,
						FileLength:    proto.Uint64(uint64(len(data))),
					},
				}
			}
			resp, err := b.client.SendMessage(ctx, jid, msg)
			if err != nil {
				b.respond(call.ID, false, nil, err.Error())
				return
			}
			sentID, sentTS = resp.ID, resp.Timestamp
		}
	}

	if len(textParts) > 0 {
		fullText := strings.Join(textParts, "")
		var msg *waE2E.Message
		if params.ReplyToMessageID != "" {
			msg = &waE2E.Message{
				ExtendedTextMessage: &waE2E.ExtendedTextMessage{
					Text: proto.String(fullText),
					ContextInfo: &waE2E.ContextInfo{
						StanzaID: proto.String(stripPrefix(params.ReplyToMessageID)),
					},
				},
			}
		} else {
			msg = &waE2E.Message{Conversation: proto.String(fullText)}
		}
		resp, err := b.client.SendMessage(ctx, jid, msg)
		if err != nil {
			b.respond(call.ID, false, nil, err.Error())
			return
		}
		sentID, sentTS = resp.ID, resp.Timestamp
	}

	if sentTS.IsZero() {
		sentTS = time.Now()
	}
	msgIDStr := params.ClientMsgID
	if sentID != "" {
		msgIDStr = "whatsapp:" + string(sentID)
	}

	b.respond(call.ID, true, HubMessage{
		Platform:         platformID,
		ChatID:           params.ChatID,
		MessageID:        msgIDStr,
		SenderID:         b.selfID(),
		SenderName:       b.selfName(),
		Timestamp:        sentTS.UnixMilli(),
		ReplyToMessageID: params.ReplyToMessageID,
		IsOutgoing:       true,
		Segments:         params.Segments,
	}, "")
}

func (b *Bridge) fetchOutgoingMediaBytes(ctx context.Context, seg HubSegment) ([]byte, string, error) {
	rawURL := strings.TrimSpace(seg.Url)
	if strings.HasPrefix(rawURL, "base64://") {
		raw, err := base64.StdEncoding.DecodeString(strings.TrimPrefix(rawURL, "base64://"))
		return raw, seg.MimeType, err
	}
	if strings.HasPrefix(rawURL, "//") {
		return nil, "", fmt.Errorf("protocol-relative media URL not allowed")
	}
	targetURL := rawURL
	if strings.HasPrefix(targetURL, "/") {
		targetURL = b.httpBase + targetURL
	}
	if !strings.HasPrefix(targetURL, "http://") && !strings.HasPrefix(targetURL, "https://") {
		raw, err := base64.StdEncoding.DecodeString(targetURL)
		if err == nil && len(raw) > 0 {
			return raw, seg.MimeType, nil
		}
		return nil, "", fmt.Errorf("unsupported media URL")
	}
	parsedTarget, err := url.Parse(targetURL)
	if err != nil {
		return nil, "", err
	}
	isHubMediaLocal := false
	if b.httpBase != "" {
		if parsedBase, err := url.Parse(b.httpBase); err == nil {
			isHubMediaLocal = strings.EqualFold(parsedTarget.Scheme, parsedBase.Scheme) &&
				strings.EqualFold(parsedTarget.Host, parsedBase.Host) &&
				strings.HasPrefix(parsedTarget.Path, "/media/")
		}
	}
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, parsedTarget.String(), nil)
	if err != nil {
		return nil, "", err
	}
	if isHubMediaLocal && strings.TrimSpace(b.adapterToken) != "" {
		req.Header.Set("X-Adapter-Token", strings.TrimSpace(b.adapterToken))
	}
	resp, err := b.httpClient.Do(req)
	if err != nil {
		return nil, "", err
	}
	defer resp.Body.Close()
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return nil, "", fmt.Errorf("media HTTP %d", resp.StatusCode)
	}
	data, err := io.ReadAll(resp.Body)
	mime := seg.MimeType
	if mime == "" {
		mime = resp.Header.Get("Content-Type")
	}
	return data, mime, err
}

func (b *Bridge) handleRecall(ctx context.Context, call CallRequest) {
	var params struct {
		ChatID    string `json:"chat_id"`
		MessageID string `json:"message_id"`
	}
	if err := json.Unmarshal(call.Params, &params); err != nil {
		b.respond(call.ID, false, nil, err.Error())
		return
	}
	jid, err := types.ParseJID(stripPrefix(params.ChatID))
	if err != nil {
		b.respond(call.ID, false, nil, err.Error())
		return
	}
	self := types.EmptyJID
	if b.client.Store.ID != nil {
		self = b.client.Store.ID.ToNonAD()
	}
	revokeMsg := b.client.BuildRevoke(jid, self, types.MessageID(stripPrefix(params.MessageID)))
	if _, err := b.client.SendMessage(ctx, jid, revokeMsg); err != nil {
		b.respond(call.ID, false, nil, err.Error())
		return
	}
	b.respond(call.ID, true, map[string]bool{"ok": true}, "")
}

func (b *Bridge) handleMarkRead(ctx context.Context, call CallRequest) {
	var params struct {
		ChatID     string   `json:"chat_id"`
		MessageIDs []string `json:"message_ids"`
	}
	if err := json.Unmarshal(call.Params, &params); err != nil {
		b.respond(call.ID, false, nil, err.Error())
		return
	}
	if len(params.MessageIDs) > 0 {
		jid, err := types.ParseJID(stripPrefix(params.ChatID))
		if err == nil {
			ids := make([]types.MessageID, 0, len(params.MessageIDs))
			for _, id := range params.MessageIDs {
				ids = append(ids, types.MessageID(stripPrefix(id)))
			}
			_ = b.client.MarkRead(ctx, ids, time.Now(), jid, jid)
		}
	}
	b.respond(call.ID, true, map[string]bool{"ok": true}, "")
}

func chatTypeOf(jid types.JID) string {
	if jid.Server == types.GroupServer {
		return "group"
	}
	return "private"
}

func stripPrefix(id string) string {
	return strings.TrimPrefix(strings.TrimSpace(id), "whatsapp:")
}

func previewOf(segs []HubSegment) string {
	var parts []string
	for _, s := range segs {
		switch s.Type {
		case "text":
			if s.Text != "" {
				parts = append(parts, s.Text)
			}
		case "image":
			parts = append(parts, "[图片]")
		case "video":
			parts = append(parts, "[视频]")
		case "audio":
			parts = append(parts, "[语音]")
		case "file":
			if s.FileName != "" {
				parts = append(parts, "[文件]"+s.FileName)
			} else {
				parts = append(parts, "[文件]")
			}
		}
	}
	return strings.TrimSpace(strings.Join(parts, " "))
}
