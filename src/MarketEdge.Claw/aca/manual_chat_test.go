package main

import (
	"encoding/json"
	"testing"
)

func TestExplicitOwnerRuns(t *testing.T) {
	for _, tc := range []struct{ market, typ, text, want string }{
		{"india", "message", "Run the India watchlist now.", "watchlist"},
		{"us", "message", "Run paper trading now", "paper"},
		{"india", "message", "Run US paper trading now", ""},
		{"india", "message", "Do not run the India watchlist now", ""},
		{"india", "message", "Explain: run paper trading now", ""},
		{"india", "tool_result", "Run paper trading now", ""},
		{"us", "message", "Force run again", "watchlist"},
		{"us", "message", "Force preview only", ""},
		{"us", "message", "Do not force run again", ""},
		{"india", "message", "Dry run schedule", "status"},
		{"us", "message", "Apply saved proposal 00000000-0000-4000-8000-000000000003 PG CROX", "apply 00000000-0000-4000-8000-000000000003 PG CROX"},
		{"us", "message", "Explain apply saved proposal 00000000-0000-4000-8000-000000000003 PG CROX", ""},
		{"india", "done", "Run paper trading now", ""},
		{"", "message", "Run paper trading now", ""},
	} {
		b, _ := json.Marshal(map[string]string{"type": tc.typ, "content": tc.text})
		if got := ownerCommand(tc.market, b); got != tc.want {
			t.Errorf("%+v => %q", tc, got)
		}
	}
}
