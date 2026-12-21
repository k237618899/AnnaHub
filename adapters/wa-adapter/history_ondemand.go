package main

import (
	"context"
	"encoding/json"
	"fmt"
	"log"
	"strings"
	"sync"
	"time"

	"go.mau.fi/whatsmeow"
	"go.mau.fi/whatsmeow/proto/waHistorySync"
	"go.mau.fi/whatsmeow/types"
)

const (
	defaultHistoryTimeout = 12 * time.Second
	defaultHistoryQuiet   = 1 * time.Second
	maxHistoryMessages    = 50
)

// historyBatchSignal describes completion information carried by one relevant
// HistorySync conversation. Absence of a completion signal is deliberately
// distinct from the zero enum value, because the protobuf getter returns 0
// when EndOfHistoryTransferType is unset.
type historyBatchSignal struct {
	complete    bool
	noMore      bool
	moreRemains bool
}

type historyOutcome int

const (
	historyOutcomeNone historyOutcome = iota
	historyOutcomeComplete
	historyOutcomeQuiet
	historyOutcomeTimeout
	historyOutcomeCanceled
)

type historyResult struct {
	Items      []*HubMessage `json:"items"`
	HasMore    bool          `json:"has_more"`
	NextCursor interface{}   `json:"next_cursor"`
	Complete   bool          `json:"complete"`
	Retryable  bool          `json:"retryable"`
	Error      string        `json:"error,omitempty"`
}

func emptyHistoryResult(complete, retryable bool, errMsg string) historyResult {
	return historyResult{
		Items:      make([]*HubMessage, 0),
		HasMore:    false,
		NextCursor: nil,
		Complete:   complete,
		Retryable:  retryable,
		Error:      errMsg,
	}
}

// historyWaiter owns all mutable state for one messages.history RPC. Incoming
// HistorySync events add batches through add; timers finalize the request.
type historyWaiter struct {
	id        string
	hubChatID string
	chatJID   types.JID
	anchorID  types.MessageID
	limit     int
	quiet     time.Duration

	mu              sync.Mutex
	items           []*HubMessage
	seen            map[string]struct{}
	outcome         historyOutcome
	noMore          bool
	moreRemains     bool
	errorMessage    string
	quietGeneration uint64
	quietTimer      *time.Timer
	hardTimer       *time.Timer
	done            chan struct{}
}

func (b *Bridge) historyWaitTimeout() time.Duration {
	if b.historyTimeout > 0 {
		return b.historyTimeout
	}
	return defaultHistoryTimeout
}

func (b *Bridge) historyQuietPeriod() time.Duration {
	if b.historyQuiet > 0 {
		return b.historyQuiet
	}
	return defaultHistoryQuiet
}

func newHistoryWaiter(callID, hubChatID string, chatJID types.JID, anchorID types.MessageID, limit int, quiet, hardTimeout time.Duration) *historyWaiter {
	if limit <= 0 || limit > maxHistoryMessages {
		limit = maxHistoryMessages
	}
	if quiet <= 0 {
		quiet = defaultHistoryQuiet
	}
	if hardTimeout <= 0 {
		hardTimeout = defaultHistoryTimeout
	}
	w := &historyWaiter{
		id:        callID,
		hubChatID: hubChatID,
		chatJID:   chatJID,
		anchorID:  anchorID,
		limit:     limit,
		quiet:     quiet,
		seen:      make(map[string]struct{}, limit),
		items:     make([]*HubMessage, 0, limit),
		done:      make(chan struct{}),
	}
	// Publish the timer while holding the waiter lock: with a very short timeout
	// the callback can start before AfterFunc returns, and finishLocked reads
	// hardTimer under the same lock.
	w.mu.Lock()
	w.hardTimer = time.AfterFunc(hardTimeout, func() {
		w.finish(historyOutcomeTimeout, fmt.Sprintf("history sync timed out after %s", hardTimeout))
	})
	w.mu.Unlock()
	return w
}

// add consumes a batch. It is non-blocking and safe to call after the waiter
// has finalized (in which case it is a no-op).
func (w *historyWaiter) add(batch []*HubMessage, signal historyBatchSignal) {
	w.mu.Lock()
	defer w.mu.Unlock()
	if w.outcome != historyOutcomeNone {
		return
	}
	if len(batch) == 0 && !signal.complete && !signal.noMore {
		return
	}
	if signal.complete || signal.noMore {
		signal.complete = true
	}
	if signal.noMore {
		w.noMore = true
	}
	if signal.moreRemains {
		w.moreRemains = true
	}
	for _, msg := range batch {
		if msg == nil || msg.MessageID == "" {
			continue
		}
		if _, duplicate := w.seen[msg.MessageID]; duplicate {
			continue
		}
		w.seen[msg.MessageID] = struct{}{}
		w.items = append(w.items, msg)
		if len(w.items) >= w.limit {
			// Reaching the requested count is enough to satisfy this RPC even
			// if the server did not send an explicit completion marker.
			w.finishLocked(historyOutcomeComplete, "")
			return
		}
	}
	if signal.complete {
		w.finishLocked(historyOutcomeComplete, "")
		return
	}
	// More HistorySync chunks may follow. Restart the short quiet window and
	// use a generation token to ignore an already-fired old timer.
	w.quietGeneration++
	generation := w.quietGeneration
	if w.quietTimer != nil {
		w.quietTimer.Stop()
	}
	w.quietTimer = time.AfterFunc(w.quiet, func() {
		w.finishQuiet(generation)
	})
}

func (w *historyWaiter) finishQuiet(generation uint64) {
	w.mu.Lock()
	defer w.mu.Unlock()
	if w.outcome != historyOutcomeNone || generation != w.quietGeneration {
		return
	}
	w.finishLocked(historyOutcomeQuiet, "history sync incomplete: quiet period elapsed before completion signal")
}

func (w *historyWaiter) finish(outcome historyOutcome, errMsg string) {
	w.mu.Lock()
	defer w.mu.Unlock()
	if w.outcome != historyOutcomeNone {
		return
	}
	w.finishLocked(outcome, errMsg)
}

func (w *historyWaiter) finishLocked(outcome historyOutcome, errMsg string) {
	if w.outcome != historyOutcomeNone {
		return
	}
	w.outcome = outcome
	w.errorMessage = errMsg
	if w.quietTimer != nil {
		w.quietTimer.Stop()
	}
	if w.hardTimer != nil {
		w.hardTimer.Stop()
	}
	close(w.done)
}

func (w *historyWaiter) cancel() {
	w.finish(historyOutcomeCanceled, "history request canceled")
}

func (w *historyWaiter) snapshot() historyResult {
	w.mu.Lock()
	defer w.mu.Unlock()
	result := historyResult{
		Items:      append(make([]*HubMessage, 0, len(w.items)), w.items...),
		NextCursor: nil,
	}
	result.HasMore = !w.noMore && (len(w.items) > 0 || w.moreRemains)
	switch w.outcome {
	case historyOutcomeComplete:
		result.Complete = true
		result.Retryable = false
	case historyOutcomeQuiet, historyOutcomeTimeout, historyOutcomeCanceled:
		result.Complete = false
		result.Retryable = true
		result.Error = w.errorMessage
	default:
		// Snapshot before finalization: report an empty retryable state.
		result.Complete = false
		result.Retryable = true
		result.Error = "history sync is still in progress"
	}
	return result
}

// historyChatJID parses the platform-qualified chat id sent by the Hub and
// normalises it to the bare JID used by WhatsApp history requests.
func historyChatJID(raw string) (types.JID, error) {
	raw = strings.TrimSpace(stripPrefix(raw))
	if raw == "" {
		return types.EmptyJID, fmt.Errorf("chat_id is empty")
	}
	jid, err := types.ParseJID(raw)
	if err != nil {
		return types.EmptyJID, err
	}
	if jid.IsEmpty() {
		return types.EmptyJID, fmt.Errorf("chat_id is empty")
	}
	return jid.ToNonAD(), nil
}

// historySignalForConversation extracts the explicit end-of-transfer marker.
// Enum values 1 and 3 mean no further history is accessible; values 0 and 2
// complete this transfer but more history may remain on the primary device.
func historySignalForConversation(conv *waHistorySync.Conversation) historyBatchSignal {
	if conv == nil {
		return historyBatchSignal{}
	}
	if conv.EndOfHistoryTransferType != nil {
		switch conv.GetEndOfHistoryTransferType() {
		case waHistorySync.Conversation_COMPLETE_AND_NO_MORE_MESSAGE_REMAIN_ON_PRIMARY,
			waHistorySync.Conversation_COMPLETE_ON_DEMAND_SYNC_WITH_MORE_MSG_ON_PRIMARY_BUT_NO_ACCESS:
			return historyBatchSignal{complete: true, noMore: true}
		default:
			return historyBatchSignal{complete: true, moreRemains: true}
		}
	}
	if conv.GetEndOfHistoryTransfer() {
		return historyBatchSignal{complete: true, moreRemains: true}
	}
	return historyBatchSignal{}
}

func (b *Bridge) notifyPendingHistory(hubChatID string, batch []*HubMessage, signal historyBatchSignal) {
	b.histMu.Lock()
	waiter := b.pendingHist[hubChatID]
	b.histMu.Unlock()
	if waiter == nil {
		return
	}
	waiter.add(batch, signal)
}

func (b *Bridge) oldestAnchor(hubChatID string) (types.MessageInfo, bool) {
	b.histMu.Lock()
	defer b.histMu.Unlock()
	anchor, ok := b.oldestMsg[hubChatID]
	if !ok {
		return types.MessageInfo{}, false
	}
	anchor.Chat = anchor.Chat.ToNonAD()
	anchor.IsGroup = anchor.Chat.Server == types.GroupServer
	return anchor, true
}

func (b *Bridge) handleHistory(ctx context.Context, call CallRequest) {
	var params struct {
		ChatID            string `json:"chat_id"`
		Limit             int    `json:"limit"`
		AnchorMessageID   string `json:"anchor_message_id"`
		AnchorTimestampMs int64  `json:"anchor_timestamp_ms"`
		AnchorIsFromMe    bool   `json:"anchor_is_from_me"`
	}
	if err := json.Unmarshal(call.Params, &params); err != nil {
		errMsg := "invalid history params: " + err.Error()
		b.respond(call.ID, false, emptyHistoryResult(false, false, errMsg), errMsg)
		return
	}

	chatJID, err := historyChatJID(params.ChatID)
	if err != nil {
		errMsg := "invalid chat_id JID: " + err.Error()
		b.respond(call.ID, false, emptyHistoryResult(false, false, errMsg), errMsg)
		return
	}
	hubChatID := platformID + ":" + chatJID.String()

	if b.client == nil || !b.client.IsLoggedIn() || !b.client.IsConnected() || b.client.Store == nil || b.client.Store.ID == nil {
		errMsg := "WhatsApp is not connected"
		b.respond(call.ID, false, emptyHistoryResult(false, true, errMsg), errMsg)
		return
	}

	count := params.Limit
	if count <= 0 || count > maxHistoryMessages {
		count = maxHistoryMessages
	}

	anchorID := types.MessageID(strings.TrimSpace(stripPrefix(params.AnchorMessageID)))
	var anchor types.MessageInfo
	if anchorID != "" {
		ts := time.Now()
		if params.AnchorTimestampMs > 0 {
			ts = time.UnixMilli(params.AnchorTimestampMs)
		}
		anchor = types.MessageInfo{
			MessageSource: types.MessageSource{
				Chat:     chatJID,
				IsFromMe: params.AnchorIsFromMe,
				IsGroup:  chatJID.Server == types.GroupServer,
			},
			ID:        anchorID,
			Timestamp: ts,
		}
	} else {
		saved, ok := b.oldestAnchor(hubChatID)
		if !ok {
			// No persisted anchor means there is nothing this sidecar can ask
			// for. This is terminal rather than a retryable failure.
			b.respond(call.ID, true, emptyHistoryResult(true, false, ""), "")
			return
		}
		anchor = saved
	}

	quiet := b.historyQuietPeriod()
	hardTimeout := b.historyWaitTimeout()
	waiter := newHistoryWaiter(call.ID, hubChatID, chatJID, anchor.ID, count, quiet, hardTimeout)

	b.histMu.Lock()
	if b.pendingHist == nil {
		b.pendingHist = make(map[string]*historyWaiter)
	}
	if _, busy := b.pendingHist[hubChatID]; busy {
		b.histMu.Unlock()
		waiter.cancel()
		errMsg := "history request already in progress for " + hubChatID
		b.respond(call.ID, false, emptyHistoryResult(false, true, errMsg), errMsg)
		return
	}
	b.pendingHist[hubChatID] = waiter
	b.histMu.Unlock()
	defer func() {
		b.histMu.Lock()
		if b.pendingHist[hubChatID] == waiter {
			delete(b.pendingHist, hubChatID)
		}
		b.histMu.Unlock()
	}()

	reqMsg := b.client.BuildHistorySyncRequest(&anchor, count)
	if reqMsg == nil {
		waiter.cancel()
		errMsg := "unable to build on-demand history request"
		b.respond(call.ID, false, emptyHistoryResult(false, false, errMsg), errMsg)
		return
	}

	log.Printf("[WA] Requesting ON_DEMAND history chat=%s anchor=%s count=%d", hubChatID, anchor.ID, count)
	// Bound the send too, not only the wait for HistorySync: the 12 second
	// budget is a hard deadline for the whole RPC.
	sendCtx, cancelSend := context.WithTimeout(ctx, hardTimeout)
	_, sendErr := b.client.SendMessage(sendCtx, b.client.Store.ID.ToNonAD(), reqMsg, whatsmeow.SendRequestExtra{Peer: true})
	cancelSend()
	if sendErr != nil {
		waiter.cancel()
		errMsg := "send on-demand history request: " + sendErr.Error()
		log.Printf("[WA] %s", errMsg)
		b.respond(call.ID, false, emptyHistoryResult(false, true, errMsg), errMsg)
		return
	}

	select {
	case <-waiter.done:
	case <-ctx.Done():
		waiter.cancel()
		<-waiter.done
	}

	result := waiter.snapshot()
	switch {
	case result.Complete:
		b.respond(call.ID, true, result, "")
	case len(result.Items) > 0:
		// Partial data is still useful and is delivered as a successful RPC so
		// the Hub can persist it; complete=false/retryable=true carry the rest.
		log.Printf("[WA] ON_DEMAND history partial chat=%s msgs=%d err=%s", hubChatID, len(result.Items), result.Error)
		b.respond(call.ID, true, result, "")
	default:
		log.Printf("[WA] ON_DEMAND history failed chat=%s err=%s", hubChatID, result.Error)
		b.respond(call.ID, false, result, result.Error)
	}
}
