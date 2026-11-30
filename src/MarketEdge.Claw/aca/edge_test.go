package main

import (
	"encoding/base64"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"testing"
)

const testOwner = "00000000-0000-4000-8000-000000000001"
const testTenant = "00000000-0000-4000-8000-000000000002"

func ownerHeaders() http.Header {
	h := http.Header{}
	h.Set("X-MS-CLIENT-PRINCIPAL-ID", testOwner)
	h.Set("X-MS-CLIENT-PRINCIPAL", base64.StdEncoding.EncodeToString([]byte(
		`{"auth_typ":"aad","claims":[{"typ":"oid","val":"`+testOwner+`"},{"typ":"tid","val":"`+testTenant+`"}]}`)))
	return h
}

func TestAutomationMutationRoutes(t *testing.T) {
	for _, tc := range []struct {
		method, path string
		want         bool
	}{
		{"POST", "/api/cron", true},
		{"PATCH", "/api/cron/settings", true},
		{"PATCH", "/api/cron/india_watchlist", true},
		{"DELETE", "/api/cron/us-paper", true},
		{"POST", "/api/cron/00000000-0000-4000-8000-000000000003/run", true},
		{"GET", "/api/cron", false},
		{"PUT", "/api/cron", false},
		{"DELETE", "/api/cron", false},
		{"POST", "/api/cron/settings", false},
		{"DELETE", "/api/cron/settings", false},
		{"POST", "/api/cron/settings/run", false},
		{"POST", "/api/cron/id/runs", false},
		{"PATCH", "/api/cron/id/run", false},
		{"POST", "/api/cron/id/run/extra", false},
		{"POST", "/api/cron/id/run/", false},
		{"POST", "/api/cron/id%2Frun", false},
		{"PATCH", "/api/cron/%73ettings", false},
		{"PATCH", "/api/cron/../config", false},
		{"PATCH", "/api/cron/", false},
		{"PATCH", "/api/config", false},
		{"POST", "/admin/paircode/new", false},
		{"POST", "/admin/reload", false},
		{"POST", "/api/version/upgrade", false},
	} {
		t.Run(tc.method+" "+tc.path, func(t *testing.T) {
			r := httptest.NewRequest(tc.method, "https://example.test"+tc.path, nil)
			if got := automationMutation(r); got != tc.want {
				t.Fatalf("automationMutation = %v, want %v", got, tc.want)
			}
		})
	}
}

func TestOwnerAutomationProxy(t *testing.T) {
	t.Setenv("MARKETEDGE_OWNER_AUTOMATIONS", "1")
	calls := 0
	upstream := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		calls++
		for key := range r.Header {
			lower := strings.ToLower(key)
			if strings.HasPrefix(lower, "x-ms-") || strings.HasPrefix(lower, "x-forwarded-") ||
				lower == "forwarded" || lower == "cookie" || lower == "x-original-url" {
				t.Errorf("private ingress header forwarded: %s", key)
			}
		}
		if r.Header.Get("Origin") != "http://"+r.Host {
			t.Error("origin was not rewritten to native loopback origin")
		}
		if r.Header.Get("Authorization") != "Bearer test-paired-owner" {
			http.Error(w, "Native pairing required.", http.StatusUnauthorized)
			return
		}
		body, err := io.ReadAll(r.Body)
		if err != nil || string(body) != `{"agent":"india_swing","enabled":false}` {
			t.Error("automation request body changed")
		}
		w.Header().Set("Content-Type", "application/json")
		w.WriteHeader(http.StatusAccepted)
		_, _ = io.WriteString(w, `{"status":"native"}`)
	}))
	defer upstream.Close()
	target, err := url.Parse(upstream.URL)
	if err != nil {
		t.Fatal(err)
	}
	handler := dashboardProxy(testOwner, testTenant, target)
	for _, tc := range []struct{ method, path string }{
		{"POST", "/api/cron"},
		{"PATCH", "/api/cron/settings"},
		{"PATCH", "/api/cron/india_watchlist"},
		{"DELETE", "/api/cron/india_watchlist"},
		{"POST", "/api/cron/india_watchlist/run"},
	} {
		t.Run(tc.method+" "+tc.path, func(t *testing.T) {
			for _, paired := range []bool{false, true} {
				r := httptest.NewRequest(tc.method, "https://example.test"+tc.path,
					strings.NewReader(`{"agent":"india_swing","enabled":false}`))
				r.Header = ownerHeaders()
				r.Header.Set("Origin", "https://example.test")
				r.Header.Set("Cookie", "private-entra-session")
				r.Header.Set("X-Forwarded-For", "192.0.2.1")
				r.Header.Set("Forwarded", "for=192.0.2.1")
				r.Header.Set("X-Original-URL", "/admin/reload")
				if paired {
					r.Header.Set("Authorization", "Bearer test-paired-owner")
				}
				w := httptest.NewRecorder()
				handler.ServeHTTP(w, r)
				want := http.StatusUnauthorized
				if paired {
					want = http.StatusAccepted
					if w.Body.String() != `{"status":"native"}` {
						t.Error("native response changed")
					}
				}
				if w.Code != want || w.Header().Get("Cache-Control") != "no-store" {
					t.Fatalf("status = %d, want %d", w.Code, want)
				}
			}
		})
	}
	if calls != 10 {
		t.Fatalf("upstream received %d calls, want 10", calls)
	}
	for _, tc := range []struct {
		name, method, path, origin string
		anonymous, duplicate       bool
		want                       int
	}{
		{"anonymous", "POST", "/api/cron", "https://example.test", true, false, 401},
		{"missing origin", "POST", "/api/cron", "", false, false, 403},
		{"cross origin", "POST", "/api/cron", "https://wrong.test", false, false, 403},
		{"duplicate origin", "POST", "/api/cron", "https://example.test", false, true, 403},
		{"config", "PATCH", "/api/config", "https://example.test", false, false, 403},
		{"config property", "PUT", "/api/config/prop", "https://example.test", false, false, 403},
		{"paircode", "POST", "/admin/paircode/new", "https://example.test", false, false, 403},
		{"reload", "POST", "/admin/reload", "https://example.test", false, false, 403},
		{"upgrade", "POST", "/api/version/upgrade", "https://example.test", false, false, 403},
	} {
		t.Run(tc.name, func(t *testing.T) {
			r := httptest.NewRequest(tc.method, "https://example.test"+tc.path, nil)
			if !tc.anonymous {
				r.Header = ownerHeaders()
			}
			r.Header.Set("Origin", tc.origin)
			if tc.duplicate {
				r.Header.Add("Origin", tc.origin)
			}
			w := httptest.NewRecorder()
			handler.ServeHTTP(w, r)
			if w.Code != tc.want {
				t.Fatalf("status = %d, want %d", w.Code, tc.want)
			}
		})
	}
	for _, setting := range []string{"", "0"} {
		t.Setenv("MARKETEDGE_OWNER_AUTOMATIONS", setting)
		r := httptest.NewRequest("POST", "https://example.test/api/cron", nil)
		r.Header = ownerHeaders()
		r.Header.Set("Origin", "https://example.test")
		w := httptest.NewRecorder()
		handler.ServeHTTP(w, r)
		if w.Code != http.StatusForbidden {
			t.Fatalf("disabled automation surface = %d", w.Code)
		}
	}
	if calls != 10 {
		t.Fatal("a denied request reached the native gateway")
	}
}

func TestDashboardDocumentReferrerPolicy(t *testing.T) {
	for _, tc := range []struct {
		status            int
		contentType, want string
	}{
		{200, "text/html; charset=utf-8", "same-origin"},
		{200, "application/json", "no-referrer"},
		{403, "text/html", "no-referrer"},
	} {
		h := http.Header{}
		h.Set("Referrer-Policy", "no-referrer")
		h.Set("Content-Type", tc.contentType)
		h.Set("Content-Security-Policy", "default-src 'self'")
		if err := dashboardResponse(&http.Response{StatusCode: tc.status, Header: h}); err != nil ||
			h.Get("Referrer-Policy") != tc.want || h.Get("Content-Security-Policy") != "default-src 'self'" {
			t.Errorf("unexpected response headers for %d %s", tc.status, tc.contentType)
		}
	}
}

func TestOwnerAndTenantRequiredEvenForPair(t *testing.T) {
	const who = "00000000-0000-4000-8000-000000000001"
	const tenant = "00000000-0000-4000-8000-000000000002"
	h := http.Header{}
	h.Set("X-MS-CLIENT-PRINCIPAL-ID", who)
	h.Set("X-MS-CLIENT-PRINCIPAL", base64.StdEncoding.EncodeToString([]byte(`{"auth_typ":"aad","claims":[{"typ":"oid","val":"`+who+`"},{"typ":"tid","val":"`+tenant+`"}]}`)))
	if !authorized(h, who, tenant) || authorized(h, tenant, who) || authorized(h, who, "") {
		t.Fatal("owner or tenant mapping failed")
	}
	for _, path := range []string{"/", "/health", "/api/pair", "/ws/chat"} {
		w := httptest.NewRecorder()
		dashboard(who, tenant).ServeHTTP(w, httptest.NewRequest("GET", "https://example.test"+path, nil))
		if w.Code != 401 {
			t.Fatalf("anonymous %s = %d", path, w.Code)
		}
	}
	for _, tc := range []struct{ method, path, origin string }{
		{"GET", "/ws/chat", "https://wrong.test"}, {"POST", "/api/config", ""},
	} {
		r := httptest.NewRequest(tc.method, "https://example.test"+tc.path, nil)
		r.Header = h.Clone()
		r.Header.Set("Origin", tc.origin)
		w := httptest.NewRecorder()
		dashboard(who, tenant).ServeHTTP(w, r)
		if w.Code != 403 {
			t.Fatalf("expected denial: %d", w.Code)
		}
	}
}
