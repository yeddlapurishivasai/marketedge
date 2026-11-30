package main

import (
	"context"
	"encoding/json"
	"net/http"
	"net/url"
	"os"
	"os/exec"
	"regexp"
	"strings"
	"sync"
	"time"

	"github.com/gorilla/websocket"
)

func marketFor(alias string) string {
	switch alias {
	case "india_swing":
		return "india"
	case "us_swing":
		return "us"
	}
	return ""
}

var savedProposalCommand = regexp.MustCompile(`^apply saved proposal ([a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}) ([a-z0-9][a-z0-9.&-]{0,29}(?: [a-z0-9][a-z0-9.&-]{0,29}){0,9})$`)

func ownerCommand(market string, frame []byte) string {
	if market != "india" && market != "us" {
		return ""
	}
	var m struct{ Type, Content string }
	if json.Unmarshal(frame, &m) != nil || m.Type != "message" {
		return ""
	}
	text := strings.TrimSuffix(strings.ToLower(strings.TrimSpace(m.Content)), ".")
	if match := savedProposalCommand.FindStringSubmatch(text); match != nil {
		return "apply " + match[1] + " " + strings.ToUpper(match[2])
	}
	switch text {
	case "run the " + market + " watchlist now", "run watchlist now", "force run", "force run again",
		"force mode", "run in force mode", "run the watchlist", "run watchlist", "run watchlist skill", "run the watchlist skill", "run watchlist in force mode", "run the watchlist in force mode",
		"force run watchlist", "force run watchlist now", "force run the " + market + " watchlist now":
		return "watchlist"
	case "dry run schedule", "schedule dry run":
		return "status"
	case "run " + market + " paper trading now", "run paper trading now":
		return "paper"
	}
	return ""
}

type manualChat struct {
	native *url.URL
	mu     sync.Mutex
	busy   map[string]bool
	run    func(context.Context, string, string) string
}

func newManualChat(native *url.URL) *manualChat {
	return &manualChat{native: native, busy: make(map[string]bool), run: runOwnerCommand}
}

func (m *manualChat) start(market string) bool {
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.busy[market] {
		return false
	}
	m.busy[market] = true
	return true
}

func (m *manualChat) finish(market string) {
	m.mu.Lock()
	defer m.mu.Unlock()
	delete(m.busy, market)
}

func runOwnerCommand(parent context.Context, market, action string) string {
	ctx, cancel := context.WithTimeout(parent, 7*time.Minute)
	defer cancel()
	args := append([]string{"-IB", "/opt/marketedge/aca/gateway.py", "manual", market}, strings.Fields(action)...)
	cmd := exec.CommandContext(ctx, "/usr/local/bin/python", args...)
	cmd.Env = []string{"PATH=/usr/local/bin:/usr/bin:/bin", "LANG=C.UTF-8",
		"IDENTITY_ENDPOINT=" + os.Getenv("IDENTITY_ENDPOINT"), "IDENTITY_HEADER=" + os.Getenv("IDENTITY_HEADER")}
	out, err := cmd.Output() // stderr may contain provider diagnostics; never forward it.
	if ctx.Err() != nil {
		return "Run interrupted or timed out. Check MarketEdge Activity before trying again."
	}
	if err != nil {
		if failed, ok := err.(*exec.ExitError); ok {
			// Classify locally. Never relay provider or native stderr to the dashboard.
			msg := strings.ToLower(string(failed.Stderr))
			switch {
			case strings.Contains(msg, "budget") && strings.Contains(msg, "409"):
				return "The session budget is already reserved, or the accepted plan changed. Check the watchlist; no automatic retry."
			case strings.Contains(msg, "http 409"):
				return "The session, candle, or portfolio state wasn't ready or changed. Check Activity before trying again."
			case strings.Contains(msg, "http 401"), strings.Contains(msg, "http 403"), strings.Contains(msg, "identity"):
				return "The workload could not authenticate to the bound MarketEdge portfolio."
			case strings.Contains(msg, "http 503"), strings.Contains(msg, "inference"):
				return "Model or market data was unavailable. Check Activity; the run was not retried."
			}
		}
		return "Run not confirmed. Check MarketEdge Activity. No automatic retry."
	}
	if len(out) > 128*1024 || !json.Valid(out) {
		return "Invalid run receipt. Check MarketEdge Activity."
	}
	return "MarketEdge PAPER " + action + " receipt (" + market + "):\n```json\n" + strings.TrimSpace(string(out)) + "\n```"
}

// Only the browser -> native direction is inspected. Native/model/tool output is opaque.
// The outer handler already enforced exact Entra owner, tenant and same-origin; native pairing remains mandatory.
func (m *manualChat) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	market := marketFor(r.URL.Query().Get("agent"))
	protocols := websocket.Subprotocols(r)
	headers := http.Header{}
	headers.Set("Origin", m.native.String())
	if auth := r.Header.Get("Authorization"); auth != "" {
		headers.Set("Authorization", auth)
	}
	dialer := websocket.Dialer{Subprotocols: protocols, HandshakeTimeout: 10 * time.Second}
	u := *r.URL
	u.Scheme = "ws"
	u.Host = m.native.Host
	up, resp, err := dialer.DialContext(r.Context(), u.String(), headers)
	if err != nil {
		if resp != nil && resp.Body != nil {
			resp.Body.Close()
		}
		http.Error(w, "Paired gateway connection required.", http.StatusUnauthorized)
		return
	}
	defer up.Close()
	upgrade := websocket.Upgrader{HandshakeTimeout: 10 * time.Second}
	if p := up.Subprotocol(); p != "" {
		upgrade.Subprotocols = []string{p}
	}
	down, err := upgrade.Upgrade(w, r, nil)
	if err != nil {
		return
	}
	defer down.Close()
	up.SetReadLimit(8 << 20)
	down.SetReadLimit(8 << 20)
	var write sync.Mutex
	send := func(kind int, b []byte) error {
		write.Lock()
		defer write.Unlock()
		down.SetWriteDeadline(time.Now().Add(20 * time.Second))
		return down.WriteMessage(kind, b)
	}
	ready := make(chan struct{})
	go func() {
		defer down.Close()
		var once sync.Once
		for {
			kind, b, e := up.ReadMessage()
			if e != nil {
				return
			}
			var evt struct{ Type string }
			if kind == websocket.TextMessage && json.Unmarshal(b, &evt) == nil && evt.Type == "session_start" {
				once.Do(func() { close(ready) })
			}
			if send(kind, b) != nil {
				return
			}
		}
	}()
	for {
		kind, b, e := down.ReadMessage()
		if e != nil {
			return
		}
		cmd := ""
		if kind == websocket.TextMessage {
			cmd = ownerCommand(market, b)
		}
		if cmd == "" {
			if up.WriteMessage(kind, b) != nil {
				return
			}
			continue
		}
		select {
		case <-ready:
		default:
			return
		}
		respond := func(text string) error {
			done, _ := json.Marshal(map[string]string{"type": "done", "full_response": text, "content": text})
			return send(websocket.TextMessage, done)
		}
		if !m.paired(r, protocols) {
			if respond("Re-pair the browser before running a paper command.") != nil {
				return
			}
		} else if m.start(market) {
			go func(action string) {
				defer m.finish(market)
				if respond(m.run(r.Context(), market, action)) != nil {
					down.Close()
				}
			}(cmd)
		} else if respond("A paper command is already running for this portfolio.") != nil {
			return
		}
	}
}

func (m *manualChat) paired(r *http.Request, protocols []string) bool {
	token := strings.TrimPrefix(r.Header.Get("Authorization"), "Bearer ")
	if token == "" {
		token = r.URL.Query().Get("token")
	}
	for _, p := range protocols {
		if strings.HasPrefix(p, "bearer.") {
			token = strings.TrimPrefix(p, "bearer.")
			break
		}
	}
	if token == "" || len(token) > 4096 {
		return false
	}
	ctx, cancel := context.WithTimeout(r.Context(), 3*time.Second)
	defer cancel()
	check, err := http.NewRequestWithContext(ctx, "GET", m.native.String()+"/api/agents/available", nil)
	if err != nil {
		return false
	}
	check.Header.Set("Authorization", "Bearer "+token)
	client := http.Client{CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	res, err := client.Do(check)
	if err != nil {
		return false
	}
	defer res.Body.Close()
	return res.StatusCode == http.StatusOK && strings.HasPrefix(res.Header.Get("Content-Type"), "application/json")
}
