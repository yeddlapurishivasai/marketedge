package main

import (
	"encoding/base64"
	"net/http"
	"net/http/httptest"
	"testing"
)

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
