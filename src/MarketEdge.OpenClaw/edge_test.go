package main

import (
	"encoding/base64"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"testing"
)

const origin = "https://mec01.fixture.centralindia.azurecontainerapps.io"

func request() *http.Request {
	r := httptest.NewRequest("GET", origin+"/oauth/provider/callback?code=fixture&state=bound", nil)
	r.Header.Set("X-Forwarded-Proto", "https")
	r.Header.Set("X-Forwarded-For", "127.0.0.1, 192.0.2.9")
	r.Header.Set("X-MS-CLIENT-PRINCIPAL-ID", "owner")
	r.Header.Set("X-MS-CLIENT-PRINCIPAL", base64.StdEncoding.EncodeToString([]byte(
		`{"auth_typ":"aad","claims":[{"typ":"tid","val":"tenant"},{"typ":"oid","val":"owner"}]}`)))
	return r
}

func TestOwnerBoundary(t *testing.T) {
	for _, tc := range []struct {
		tenant, owner, header, value string
	}{
		{"wrong", "owner", "", ""},
		{"tenant", "admin", "", ""},
		{"tenant", "owner", "X-Ms-Client-Principal", ""},
		{"tenant", "owner", "X-Forwarded-Proto", "http"},
		{"tenant", "owner", "X-Forwarded-For", "192.0.2.3, 127.0.0.1"},
		{"tenant", "owner", "Upgrade", "websocket"},
	} {
		r := request()
		if tc.header != "" {
			r.Header.Set(tc.header, tc.value)
		}
		r.Header.Set("X-Mec-User", "mec-owner")
		w := httptest.NewRecorder()
		gateway(origin, tc.tenant, tc.owner, nil).ServeHTTP(w, r)
		if w.Code != 403 {
			t.Fatalf("Expected denial for %v", tc)
		}
	}
}

func TestCallbackAndWebSocket(t *testing.T) {
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.RequestURI() != "/oauth/provider/callback?code=fixture&state=bound" ||
			r.Host != strings.TrimPrefix(origin, "https://") || r.Header.Get("X-Mec-User") != "mec-owner" ||
			r.Header.Get("X-Forwarded-For") != "192.0.2.9" || r.Header.Get("X-Ms-Client-Principal") != "" ||
			r.Header.Get("X-Openclaw-Scopes") != "" || r.Header.Get("Cookie") != "binding=fixture" ||
			r.Header.Get("Authorization") != "" {
			t.Error("Invalid identity, cookie or callback forwarding")
		}
		w.Header().Set("Seen-Upgrade", r.Header.Get("Upgrade"))
	}))
	defer server.Close()
	upstream, _ := url.Parse(server.URL)
	for _, upgrade := range []string{"", "websocket"} {
		r := request()
		if upgrade != "" {
			r.Header.Set("Origin", origin)
			r.Header.Set("Connection", "Upgrade")
			r.Header.Set("Upgrade", upgrade)
		}
		r.Header.Set("X-OpenClaw-Scopes", "operator.admin")
		r.Header.Set("Authorization", "fixture")
		r.Header.Set("Cookie", "AppServiceAuthSession=unrelated; binding=fixture")
		w := httptest.NewRecorder()
		gateway(origin, "tenant", "owner", upstream).ServeHTTP(w, r)
		if w.Code != 200 || w.Header().Get("Seen-Upgrade") != upgrade {
			t.Fatal("Owner request did not reach the gateway")
		}
	}
}
