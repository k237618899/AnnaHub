package main

import (
	"context"
	"encoding/json"
	"strings"
	"testing"
	"time"

	"go.mau.fi/whatsmeow/proto/waHistorySync"
	"go.mau.fi/whatsmeow/types"
)

func historyTestMessage(id string) *HubMessage {
	return &HubMessage{
		Platform:  platformID,
		ChatID:    "whatsapp:15551234567@s.whatsapp.net",
		MessageID: id,
		SenderID:  "whatsapp:15557654321@s.whatsapp.net",
		Timestamp: 1700000000000,
		Segments:  []HubSegment{{Type: "text", Text: "message " + id}},
	}
}

func historyResultHasIDs(t *testing.T, result historyResult, want ...string) {
	t.Helper()
	if len(result.Items) != len(want) {
		t.Fatalf("history items = %d (%v), want %d (%v)", len(result.Items), historyResultIDs(result), len(want), want)
	}
	for i, id := range want {
		if result.Items[i] == nil || result.Items[i].MessageID != id {
			t.Fatalf("history item[%d] = %#v, want message_id %q", i, result.Items[i], id)
		}
	}
}

func historyResultIDs(result historyResult) []string {
	ids := make([]string, 0, len(result.Items))
	for _, msg := range result.Items {
		if msg != nil {
			ids = append(ids, msg.MessageID)
		}
	}
	return ids
}

func waitForHistoryWaiter(t *testing.T, w *historyWaiter, timeout time.Duration) historyResult {
	t.Helper()
	select {
	case <-w.done:
		return w.snapshot()
	case <-time.After(timeout):
		t.Fatal("timed out waiting for history waiter to finish")
		return historyResult{}
	}
}

func assertHistoryWaiterOpen(t *testing.T, w *historyWaiter) {
	t.Helper()
	select {
	case <-w.done:
		t.Fatal("history waiter finished earlier than expected")
	default:
	}
}

func endOfHistoryTypePtr(v waHistorySync.Conversation_EndOfHistoryTransferType) *waHistorySync.Conversation_EndOfHistoryTransferType {
	return &v
}

func boolPtr(v bool) *bool {
	return &v
}

func TestHistorySignalForConversation(t *testing.T) {
	tests := []struct {
		name string
		conv *waHistorySync.Conversation
		want historyBatchSignal
	}{
		{name: "nil conversation", conv: nil, want: historyBatchSignal{}},
		{name: "no completion marker", conv: &waHistorySync.Conversation{}, want: historyBatchSignal{}},
		{
			name: "more messages remain",
			conv: &waHistorySync.Conversation{EndOfHistoryTransferType: endOfHistoryTypePtr(waHistorySync.Conversation_COMPLETE_BUT_MORE_MESSAGES_REMAIN_ON_PRIMARY)},
			want: historyBatchSignal{complete: true, moreRemains: true},
		},
		{
			name: "complete and no more messages",
			conv: &waHistorySync.Conversation{EndOfHistoryTransferType: endOfHistoryTypePtr(waHistorySync.Conversation_COMPLETE_AND_NO_MORE_MESSAGE_REMAIN_ON_PRIMARY)},
			want: historyBatchSignal{complete: true, noMore: true},
		},
		{
			name: "on-demand complete but more messages remain",
			conv: &waHistorySync.Conversation{EndOfHistoryTransferType: endOfHistoryTypePtr(waHistorySync.Conversation_COMPLETE_ON_DEMAND_SYNC_BUT_MORE_MSG_REMAIN_ON_PRIMARY)},
			want: historyBatchSignal{complete: true, moreRemains: true},
		},
		{
			name: "on-demand complete with no further access",
			conv: &waHistorySync.Conversation{EndOfHistoryTransferType: endOfHistoryTypePtr(waHistorySync.Conversation_COMPLETE_ON_DEMAND_SYNC_WITH_MORE_MSG_ON_PRIMARY_BUT_NO_ACCESS)},
			want: historyBatchSignal{complete: true, noMore: true},
		},
		{
			name: "legacy end-of-transfer flag",
			conv: &waHistorySync.Conversation{EndOfHistoryTransfer: boolPtr(true)},
			want: historyBatchSignal{complete: true, moreRemains: true},
		},
		{
			name: "legacy flag false is not a signal",
			conv: &waHistorySync.Conversation{EndOfHistoryTransfer: boolPtr(false)},
			want: historyBatchSignal{},
		},
		{
			name: "typed marker takes precedence over legacy flag",
			conv: &waHistorySync.Conversation{
				EndOfHistoryTransfer:     boolPtr(true),
				EndOfHistoryTransferType: endOfHistoryTypePtr(waHistorySync.Conversation_COMPLETE_AND_NO_MORE_MESSAGE_REMAIN_ON_PRIMARY),
			},
			want: historyBatchSignal{complete: true, noMore: true},
		},
	}
	for _, tc := range tests {
		t.Run(tc.name, func(t *testing.T) {
			if got := historySignalForConversation(tc.conv); got != tc.want {
				t.Fatalf("historySignalForConversation() = %+v, want %+v", got, tc.want)
			}
		})
	}
}

func TestHistoryChatJID(t *testing.T) {
	tests := []struct {
		name    string
		raw     string
		want    string
		wantErr string
	}{
		{
			name: "platform-prefixed user jid",
			raw:  "whatsapp:15551234567@s.whatsapp.net",
			want: "15551234567@s.whatsapp.net",
		},
		{
			name: "trimmed group jid",
			raw:  "  whatsapp:120363000000000001@g.us  ",
			want: "120363000000000001@g.us",
		},
		{
			name: "device and ad suffix removed",
			raw:  "whatsapp:15551234567:12@s.whatsapp.net",
			want: "15551234567@s.whatsapp.net",
		},
		{name: "empty", raw: "", wantErr: "chat_id is empty"},
		{name: "whitespace only", raw: "   ", wantErr: "chat_id is empty"},
		{name: "prefix only", raw: "whatsapp:", wantErr: "chat_id is empty"},
	}
	for _, tc := range tests {
		t.Run(tc.name, func(t *testing.T) {
			got, err := historyChatJID(tc.raw)
			if tc.wantErr != "" {
				if err == nil || !strings.Contains(err.Error(), tc.wantErr) {
					t.Fatalf("historyChatJID(%q) error = %v, want substring %q", tc.raw, err, tc.wantErr)
				}
				return
			}
			if err != nil {
				t.Fatalf("historyChatJID(%q) error = %v", tc.raw, err)
			}
			if got.String() != tc.want {
				t.Fatalf("historyChatJID(%q) = %q, want %q", tc.raw, got.String(), tc.want)
			}
			if got.Device != 0 || got.RawAgent != 0 {
				t.Fatalf("historyChatJID(%q) = %+v, want bare non-AD JID", tc.raw, got)
			}
		})
	}
}

func TestHistoryWaiterDefaultsAndLimits(t *testing.T) {
	chat := types.NewJID("15551234567", types.DefaultUserServer)
	waiters := []struct {
		name      string
		limit     int
		quiet     time.Duration
		hard      time.Duration
		wantLimit int
		wantQuiet time.Duration
	}{
		{name: "defaults", limit: 0, quiet: 0, hard: 0, wantLimit: maxHistoryMessages, wantQuiet: defaultHistoryQuiet},
		{name: "clamp negative limit", limit: -5, quiet: time.Hour, hard: time.Hour, wantLimit: maxHistoryMessages, wantQuiet: time.Hour},
		{name: "clamp limit above maximum", limit: 999, quiet: time.Hour, hard: time.Hour, wantLimit: maxHistoryMessages, wantQuiet: time.Hour},
		{name: "keep requested limit", limit: 7, quiet: time.Hour, hard: time.Hour, wantLimit: 7, wantQuiet: time.Hour},
	}
	for _, tc := range waiters {
		t.Run(tc.name, func(t *testing.T) {
			w := newHistoryWaiter("req", platformID+":"+chat.String(), chat, "anchor", tc.limit, tc.quiet, tc.hard)
			defer w.cancel()
			if w.limit != tc.wantLimit || w.quiet != tc.wantQuiet {
				t.Fatalf("waiter limit=%d quiet=%s, want limit=%d quiet=%s", w.limit, w.quiet, tc.wantLimit, tc.wantQuiet)
			}
			if w.id != "req" || w.hubChatID != platformID+":"+chat.String() || w.chatJID != chat || w.anchorID != "anchor" {
				t.Fatalf("waiter identity fields not preserved: %+v", w)
			}
		})
	}

	if got := defaultHistoryTimeout; got != 12*time.Second {
		t.Fatalf("defaultHistoryTimeout = %s, want 12s", got)
	}
	if got := maxHistoryMessages; got != 50 {
		t.Fatalf("maxHistoryMessages = %d, want 50", got)
	}
	b := &Bridge{}
	if got := b.historyWaitTimeout(); got != 12*time.Second {
		t.Fatalf("Bridge.historyWaitTimeout default = %s, want 12s", got)
	}
	if got := b.historyQuietPeriod(); got != defaultHistoryQuiet {
		t.Fatalf("Bridge.historyQuietPeriod default = %s, want %s", got, defaultHistoryQuiet)
	}
	b.historyTimeout = 3 * time.Second
	b.historyQuiet = 200 * time.Millisecond
	if got := b.historyWaitTimeout(); got != 3*time.Second {
		t.Fatalf("Bridge.historyWaitTimeout override = %s, want 3s", got)
	}
	if got := b.historyQuietPeriod(); got != 200*time.Millisecond {
		t.Fatalf("Bridge.historyQuietPeriod override = %s, want 200ms", got)
	}
}

func TestHistoryWaiterCollectsBatchesAndDeduplicates(t *testing.T) {
	chat := types.NewJID("120363000000000002", types.GroupServer)
	w := newHistoryWaiter("req-1", platformID+":"+chat.String(), chat, "anchor", 50, time.Hour, time.Hour)
	defer w.cancel()
	m1, m2, m3, m4 := historyTestMessage("M-1"), historyTestMessage("M-2"), historyTestMessage("M-3"), historyTestMessage("M-4")

	w.add([]*HubMessage{m1, nil, &HubMessage{}, m2}, historyBatchSignal{})
	assertHistoryWaiterOpen(t, w)
	if snapshot := w.snapshot(); snapshot.Complete || !snapshot.Retryable || len(snapshot.Items) != 2 {
		t.Fatalf("in-progress snapshot after first batch = %+v", snapshot)
	}

	w.add([]*HubMessage{m2, m3}, historyBatchSignal{complete: true, moreRemains: true})
	result := waitForHistoryWaiter(t, w, time.Second)
	historyResultHasIDs(t, result, "M-1", "M-2", "M-3")
	if !result.Complete || result.Retryable || result.Error != "" {
		t.Fatalf("complete result flags = complete:%v retryable:%v error:%q", result.Complete, result.Retryable, result.Error)
	}
	if !result.HasMore {
		t.Fatal("complete batch with moreRemains=true should report has_more=true")
	}
	if result.NextCursor != nil {
		t.Fatalf("next_cursor = %#v, want nil", result.NextCursor)
	}

	// Batches arriving after finalization must not mutate the result or panic.
	w.add([]*HubMessage{m4}, historyBatchSignal{complete: true, noMore: true})
	w.cancel()
	after := w.snapshot()
	historyResultHasIDs(t, after, "M-1", "M-2", "M-3")
	if !after.Complete || after.Retryable || !after.HasMore || after.Error != "" {
		t.Fatalf("late batch/cancel changed finalized result: %+v", after)
	}
}

func TestHistoryWaiterCompletesWithNoMore(t *testing.T) {
	chat := types.NewJID("15557654321", types.DefaultUserServer)
	w := newHistoryWaiter("req-nomore", platformID+":"+chat.String(), chat, "anchor", 50, time.Hour, time.Hour)
	defer w.cancel()

	w.add([]*HubMessage{historyTestMessage("M-1")}, historyBatchSignal{})
	assertHistoryWaiterOpen(t, w)

	// An empty batch can still carry the terminal end-of-history signal.
	w.add(nil, historyBatchSignal{noMore: true})
	result := waitForHistoryWaiter(t, w, time.Second)
	historyResultHasIDs(t, result, "M-1")
	if !result.Complete || result.Retryable || result.Error != "" {
		t.Fatalf("no-more result flags = complete:%v retryable:%v error:%q", result.Complete, result.Retryable, result.Error)
	}
	if result.HasMore {
		t.Fatal("no-more completion must report has_more=false")
	}
	if snapshot := w.snapshot(); snapshot.Complete != result.Complete || snapshot.HasMore != result.HasMore {
		t.Fatalf("snapshot after completion changed: %+v vs %+v", snapshot, result)
	}
}

func TestHistoryWaiterReachesLimit(t *testing.T) {
	chat := types.NewJID("15550000001", types.DefaultUserServer)
	w := newHistoryWaiter("req-limit", platformID+":"+chat.String(), chat, "anchor", 2, time.Hour, time.Hour)
	defer w.cancel()

	w.add([]*HubMessage{historyTestMessage("M-1"), historyTestMessage("M-2"), historyTestMessage("M-3")}, historyBatchSignal{})
	result := waitForHistoryWaiter(t, w, time.Second)
	historyResultHasIDs(t, result, "M-1", "M-2")
	if !result.Complete || result.Retryable || result.Error != "" {
		t.Fatalf("limit result flags = complete:%v retryable:%v error:%q", result.Complete, result.Retryable, result.Error)
	}
	if !result.HasMore {
		t.Fatal("reaching a limited page should report has_more=true when noMore was not signalled")
	}

	w.add([]*HubMessage{historyTestMessage("M-3")}, historyBatchSignal{complete: true, noMore: true})
	if snapshot := w.snapshot(); snapshot.Complete != result.Complete || len(snapshot.Items) != 2 || !snapshot.HasMore {
		t.Fatalf("late batch changed limit-finalized result: %+v", snapshot)
	}
}

func TestHistoryWaiterStaleQuietTimerIsIgnored(t *testing.T) {
	chat := types.NewJID("15550000002", types.DefaultUserServer)
	w := newHistoryWaiter("req-quiet", platformID+":"+chat.String(), chat, "anchor", 50, time.Hour, time.Hour)
	defer w.cancel()

	w.add([]*HubMessage{historyTestMessage("M-1")}, historyBatchSignal{})
	w.mu.Lock()
	firstGeneration := w.quietGeneration
	w.mu.Unlock()
	w.add([]*HubMessage{historyTestMessage("M-2")}, historyBatchSignal{})
	w.mu.Lock()
	secondGeneration := w.quietGeneration
	w.mu.Unlock()
	if secondGeneration != firstGeneration+1 {
		t.Fatalf("quiet generation = %d after second batch, want %d", secondGeneration, firstGeneration+1)
	}

	// Simulate a quiet timer from the first batch firing late: it must neither
	// finish the waiter nor discard the second batch.
	w.finishQuiet(firstGeneration)
	assertHistoryWaiterOpen(t, w)
	inProgress := w.snapshot()
	historyResultHasIDs(t, inProgress, "M-1", "M-2")
	if inProgress.Complete || !inProgress.Retryable || inProgress.Error != "history sync is still in progress" {
		t.Fatalf("stale quiet timer changed in-progress snapshot: %+v", inProgress)
	}

	w.finishQuiet(secondGeneration)
	result := waitForHistoryWaiter(t, w, time.Second)
	historyResultHasIDs(t, result, "M-1", "M-2")
	if result.Complete || !result.Retryable {
		t.Fatalf("quiet result flags = complete:%v retryable:%v, want false/true", result.Complete, result.Retryable)
	}
	if !strings.Contains(result.Error, "quiet period elapsed before completion signal") {
		t.Fatalf("quiet result error = %q", result.Error)
	}
	if !result.HasMore {
		t.Fatal("quiet partial result with buffered messages should report has_more=true")
	}
	w.finish(historyOutcomeComplete, "")
	if snapshot := w.snapshot(); snapshot.Complete || snapshot.Retryable != true || len(snapshot.Items) != 2 {
		t.Fatalf("finish after quiet was not ignored: %+v", snapshot)
	}
}

func TestHistoryWaiterQuietPeriodFires(t *testing.T) {
	chat := types.NewJID("15550000003", types.DefaultUserServer)
	w := newHistoryWaiter("req-quiet-timer", platformID+":"+chat.String(), chat, "anchor", 50, 25*time.Millisecond, 2*time.Second)
	defer w.cancel()
	w.add([]*HubMessage{historyTestMessage("M-1")}, historyBatchSignal{})
	result := waitForHistoryWaiter(t, w, time.Second)
	historyResultHasIDs(t, result, "M-1")
	if result.Complete || !result.Retryable || !strings.Contains(result.Error, "history sync incomplete: quiet period elapsed") {
		t.Fatalf("quiet timer result = %+v", result)
	}
	if !result.HasMore {
		t.Fatal("quiet partial result should report has_more=true")
	}
}

func TestHistoryWaiterHardTimeout(t *testing.T) {
	chat := types.NewJID("15550000004", types.DefaultUserServer)
	t.Run("with buffered messages", func(t *testing.T) {
		w := newHistoryWaiter("req-hard-timeout", platformID+":"+chat.String(), chat, "anchor", 50, time.Hour, 40*time.Millisecond)
		defer w.cancel()
		w.add([]*HubMessage{historyTestMessage("M-1"), historyTestMessage("M-2")}, historyBatchSignal{})
		result := waitForHistoryWaiter(t, w, time.Second)
		historyResultHasIDs(t, result, "M-1", "M-2")
		if result.Complete || !result.Retryable || !strings.Contains(result.Error, "history sync timed out after") {
			t.Fatalf("hard timeout result = %+v", result)
		}
		if !result.HasMore {
			t.Fatal("timed-out partial result should report has_more=true")
		}
		w.add([]*HubMessage{historyTestMessage("M-3")}, historyBatchSignal{complete: true, noMore: true})
		after := w.snapshot()
		historyResultHasIDs(t, after, "M-1", "M-2")
		if after.Complete || !after.Retryable {
			t.Fatalf("late batch changed timeout outcome: %+v", after)
		}
	})

	t.Run("empty timeout", func(t *testing.T) {
		w := newHistoryWaiter("req-hard-timeout-empty", platformID+":"+chat.String(), chat, "anchor", 50, time.Hour, 40*time.Millisecond)
		defer w.cancel()
		result := waitForHistoryWaiter(t, w, time.Second)
		if result.Items == nil || len(result.Items) != 0 {
			t.Fatalf("empty timeout items = %#v, want non-nil empty slice", result.Items)
		}
		if result.Complete || !result.Retryable || !strings.Contains(result.Error, "history sync timed out after") {
			t.Fatalf("empty hard timeout result = %+v", result)
		}
		if result.HasMore {
			t.Fatal("empty timeout must report has_more=false")
		}
	})
}

func TestHistoryWaiterCancelAndInProgressSnapshot(t *testing.T) {
	chat := types.NewJID("15550000005", types.DefaultUserServer)
	w := newHistoryWaiter("req-cancel", platformID+":"+chat.String(), chat, "anchor", 50, time.Hour, time.Hour)
	defer w.cancel()

	initial := w.snapshot()
	if initial.Items == nil || len(initial.Items) != 0 || initial.Complete || !initial.Retryable {
		t.Fatalf("initial in-progress snapshot = %+v", initial)
	}
	if initial.Error != "history sync is still in progress" || initial.HasMore || initial.NextCursor != nil {
		t.Fatalf("initial in-progress flags = %+v", initial)
	}

	w.add([]*HubMessage{historyTestMessage("M-1")}, historyBatchSignal{})
	assertHistoryWaiterOpen(t, w)
	if snapshot := w.snapshot(); len(snapshot.Items) != 1 || !snapshot.HasMore || !snapshot.Retryable || snapshot.Complete {
		t.Fatalf("in-progress snapshot after a batch = %+v", snapshot)
	}

	w.cancel()
	result := waitForHistoryWaiter(t, w, time.Second)
	historyResultHasIDs(t, result, "M-1")
	if result.Complete || !result.Retryable || result.Error != "history request canceled" {
		t.Fatalf("canceled result = %+v", result)
	}
	if !result.HasMore {
		t.Fatal("canceled partial result should report has_more=true")
	}
	w.cancel()
	w.finish(historyOutcomeComplete, "")
	after := w.snapshot()
	if after.Complete || !after.Retryable || after.Error != "history request canceled" {
		t.Fatalf("second cancellation/finish overrode canceled outcome: %+v", after)
	}
}

func TestNotifyPendingHistoryRoutesByHubChatID(t *testing.T) {
	chat := types.NewJID("120363000000000003", types.GroupServer)
	hubChatID := platformID + ":" + chat.String()
	w := newHistoryWaiter("req-notify", hubChatID, chat, "anchor", 50, time.Hour, time.Hour)
	defer w.cancel()
	b := &Bridge{pendingHist: map[string]*historyWaiter{hubChatID: w}}

	// A batch for another chat must not reach this waiter.
	b.notifyPendingHistory("whatsapp:15559999999@s.whatsapp.net", []*HubMessage{historyTestMessage("OTHER")}, historyBatchSignal{complete: true, noMore: true})
	assertHistoryWaiterOpen(t, w)
	// An unknown chat without a waiter is a harmless no-op.
	b.notifyPendingHistory("whatsapp:15558888888@s.whatsapp.net", []*HubMessage{historyTestMessage("OTHER")}, historyBatchSignal{})

	b.notifyPendingHistory(hubChatID, []*HubMessage{historyTestMessage("M-1"), historyTestMessage("M-2")}, historyBatchSignal{noMore: true})
	result := waitForHistoryWaiter(t, w, time.Second)
	historyResultHasIDs(t, result, "M-1", "M-2")
	if !result.Complete || result.Retryable || result.HasMore {
		t.Fatalf("notified result = %+v", result)
	}
}

func TestHistoryResultJSONContract(t *testing.T) {
	chat := types.NewJID("15550000006", types.DefaultUserServer)
	completeWaiter := newHistoryWaiter("req-json-complete", platformID+":"+chat.String(), chat, "anchor", 1, time.Hour, time.Hour)
	defer completeWaiter.cancel()
	completeWaiter.add([]*HubMessage{historyTestMessage("M-1")}, historyBatchSignal{})
	complete := waitForHistoryWaiter(t, completeWaiter, time.Second)

	raw, err := json.Marshal(complete)
	if err != nil {
		t.Fatalf("marshal complete history result: %v", err)
	}
	var fields map[string]json.RawMessage
	if err := json.Unmarshal(raw, &fields); err != nil {
		t.Fatalf("unmarshal complete history result fields: %v", err)
	}
	for _, key := range []string{"items", "has_more", "next_cursor", "complete", "retryable"} {
		if _, ok := fields[key]; !ok {
			t.Fatalf("complete result JSON missing %q: %s", key, raw)
		}
	}
	if _, ok := fields["error"]; ok {
		t.Fatalf("complete result without error should omit the error field: %s", raw)
	}
	if len(fields) != 5 {
		t.Fatalf("complete result JSON keys = %v, want exactly items, has_more, next_cursor, complete, retryable", fields)
	}
	if string(fields["has_more"]) != "true" || string(fields["complete"]) != "true" || string(fields["retryable"]) != "false" || string(fields["next_cursor"]) != "null" {
		t.Fatalf("complete result values = has_more:%s complete:%s retryable:%s next_cursor:%s",
			fields["has_more"], fields["complete"], fields["retryable"], fields["next_cursor"])
	}
	var items []map[string]interface{}
	if err := json.Unmarshal(fields["items"], &items); err != nil {
		t.Fatalf("unmarshal history items: %v", err)
	}
	if len(items) != 1 || items[0]["message_id"] != "M-1" || items[0]["chat_id"] != "whatsapp:15551234567@s.whatsapp.net" {
		t.Fatalf("history items JSON = %#v", items)
	}

	partial := emptyHistoryResult(false, true, "history sync incomplete: quiet period elapsed before completion signal")
	raw, err = json.Marshal(partial)
	if err != nil {
		t.Fatalf("marshal partial history result: %v", err)
	}
	fields = nil
	if err := json.Unmarshal(raw, &fields); err != nil {
		t.Fatalf("unmarshal partial history result fields: %v", err)
	}
	if len(fields) != 6 {
		t.Fatalf("partial result JSON keys = %v, want six keys including error: %s", fields, raw)
	}
	if string(fields["has_more"]) != "false" || string(fields["complete"]) != "false" || string(fields["retryable"]) != "true" ||
		string(fields["next_cursor"]) != "null" || string(fields["items"]) != "[]" {
		t.Fatalf("partial result JSON = %s", raw)
	}
	var errText string
	if err := json.Unmarshal(fields["error"], &errText); err != nil || errText != partial.Error {
		t.Fatalf("partial result error = %q (decode err %v), want %q", errText, err, partial.Error)
	}
	for _, camelKey := range []string{"hasMore", "nextCursor", "isComplete", "senderAvatarUrl"} {
		if _, ok := fields[camelKey]; ok {
			t.Fatalf("history result unexpectedly contains camelCase key %q: %s", camelKey, raw)
		}
	}
}

func TestHistoryResponseEnvelopeContract(t *testing.T) {
	b, envelopes := newTestWSBridge(t, "http://127.0.0.1:1", "hub-secret")
	partial := emptyHistoryResult(false, true, "history sync incomplete: quiet period elapsed before completion signal")
	partial.Items = append(partial.Items, historyTestMessage("M-1"))
	partial.HasMore = true
	b.respond("hist-partial", true, partial, "")
	response := decodeWireResponse(t, waitHubEnvelope(t, envelopes))
	if !response.Ok || response.ID != "hist-partial" || response.Error != "" {
		t.Fatalf("partial response envelope = %+v", response)
	}
	if total, ok := response.Data["complete"].(bool); !ok || total {
		t.Fatalf("partial response complete = %#v, want false", response.Data["complete"])
	}
	if retryable, ok := response.Data["retryable"].(bool); !ok || !retryable {
		t.Fatalf("partial response retryable = %#v, want true", response.Data["retryable"])
	}
	if hasMore, ok := response.Data["has_more"].(bool); !ok || !hasMore {
		t.Fatalf("partial response has_more = %#v, want true", response.Data["has_more"])
	}
	if errText, ok := response.Data["error"].(string); !ok || errText != partial.Error {
		t.Fatalf("partial response data.error = %#v, want %q", response.Data["error"], partial.Error)
	}

	empty := emptyHistoryResult(false, true, "history sync timed out after 12s")
	b.respond("hist-timeout", false, empty, empty.Error)
	response = decodeWireResponse(t, waitHubEnvelope(t, envelopes))
	if response.Ok || response.ID != "hist-timeout" || response.Error != empty.Error {
		t.Fatalf("timeout response envelope = %+v", response)
	}
	if retryable, ok := response.Data["retryable"].(bool); !ok || !retryable {
		t.Fatalf("timeout response retryable = %#v, want true", response.Data["retryable"])
	}
	if errText, ok := response.Data["error"].(string); !ok || errText != empty.Error {
		t.Fatalf("timeout response data.error = %#v, want %q", response.Data["error"], empty.Error)
	}
}

func TestHandleHistoryEarlyErrors(t *testing.T) {
	b, envelopes := newTestWSBridge(t, "http://127.0.0.1:1", "hub-secret")
	tests := []struct {
		name          string
		id            string
		params        string
		wantRetryable bool
		wantErrSub    string
	}{
		{
			name:          "malformed json",
			id:            "hist-bad-json",
			params:        `{`,
			wantRetryable: false,
			wantErrSub:    "invalid history params",
		},
		{
			name:          "empty chat jid",
			id:            "hist-empty-chat",
			params:        `{"chat_id":"whatsapp:"}`,
			wantRetryable: false,
			wantErrSub:    "invalid chat_id JID",
		},
		{
			name:          "not connected",
			id:            "hist-not-connected",
			params:        `{"chat_id":"whatsapp:15551234567@s.whatsapp.net","limit":10}`,
			wantRetryable: true,
			wantErrSub:    "WhatsApp is not connected",
		},
	}
	for _, tc := range tests {
		t.Run(tc.name, func(t *testing.T) {
			b.handleHistory(context.Background(), CallRequest{
				ID:     tc.id,
				Action: "messages.history",
				Params: json.RawMessage(tc.params),
			})
			response := decodeWireResponse(t, waitHubEnvelope(t, envelopes))
			if response.Ok || response.ID != tc.id || !strings.Contains(response.Error, tc.wantErrSub) {
				t.Fatalf("handleHistory response = %+v, want ok=false id=%q error containing %q", response, tc.id, tc.wantErrSub)
			}
			if response.Data == nil {
				t.Fatal("handleHistory failure response is missing data")
			}
			if complete, ok := response.Data["complete"].(bool); !ok || complete {
				t.Fatalf("failure data.complete = %#v, want false", response.Data["complete"])
			}
			if retryable, ok := response.Data["retryable"].(bool); !ok || retryable != tc.wantRetryable {
				t.Fatalf("failure data.retryable = %#v, want %v", response.Data["retryable"], tc.wantRetryable)
			}
			if hasMore, ok := response.Data["has_more"].(bool); !ok || hasMore {
				t.Fatalf("failure data.has_more = %#v, want false", response.Data["has_more"])
			}
			if cursor, ok := response.Data["next_cursor"]; !ok || cursor != nil {
				t.Fatalf("failure data.next_cursor = %#v (present=%v), want present null", cursor, ok)
			}
			items, ok := response.Data["items"].([]interface{})
			if !ok || len(items) != 0 {
				t.Fatalf("failure data.items = %#v, want empty array", response.Data["items"])
			}
			errText, ok := response.Data["error"].(string)
			if !ok || !strings.Contains(errText, tc.wantErrSub) {
				t.Fatalf("failure data.error = %#v, want string containing %q", response.Data["error"], tc.wantErrSub)
			}
		})
	}
}
