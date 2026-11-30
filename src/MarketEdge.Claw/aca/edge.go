// The native gateway stays loopback-only even when the owner dashboard is open.
// Deploy this listener only behind Container Apps' required Entra authentication.
package main

import (
	"encoding/base64"
	"encoding/json"
	"io"
	"log"
	"net/http"
	"net/http/httputil"
	"net/url"
	"os"
	"regexp"
	"strings"
	"time"
)

var guid = regexp.MustCompile(`^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$`)
var cronJobPath = regexp.MustCompile(`^/api/cron/([A-Za-z0-9_-]+)(/run)?$`)

func automationMutation(r *http.Request) bool {
	if r.URL.RawPath != "" && r.URL.RawPath != r.URL.Path {
		return false
	}
	switch r.URL.Path {
	case "/api/cron":
		return r.Method == http.MethodPost
	case "/api/cron/settings":
		return r.Method == http.MethodPatch
	}
	match := cronJobPath.FindStringSubmatch(r.URL.Path)
	if match == nil || match[1] == "settings" {
		return false
	}
	if match[2] == "/run" {
		return r.Method == http.MethodPost
	}
	return r.Method == http.MethodPatch || r.Method == http.MethodDelete
}

func dashboardResponse(r *http.Response) error {
	contentType, _, _ := strings.Cut(r.Header.Get("Content-Type"), ";")
	if r.StatusCode == http.StatusOK && strings.EqualFold(strings.TrimSpace(contentType), "text/html") {
		// ACA Easy Auth checks the browser's Referer on session-cookie POSTs.
		// Permit it only on this origin; never send it to external sites.
		r.Header.Set("Referrer-Policy", "same-origin")
	}
	return nil
}

func authorized(h http.Header, owner, tenant string) bool {
	if !guid.MatchString(owner) || !guid.MatchString(tenant) ||
		len(h.Values("X-Ms-Client-Principal-Id")) != 1 || !strings.EqualFold(h.Get("X-Ms-Client-Principal-Id"), owner) ||
		len(h.Values("X-Ms-Client-Principal")) != 1 {
		return false
	}
	s := h.Get("X-Ms-Client-Principal")
	if len(s) > 32768 {
		return false
	}
	raw, err := base64.StdEncoding.DecodeString(s)
	if err != nil {
		return false
	}
	var p struct {
		AuthType string `json:"auth_typ"`
		Claims   []struct{ Typ, Val string }
	}
	if json.Unmarshal(raw, &p) != nil || !strings.EqualFold(p.AuthType, "aad") {
		return false
	}
	var t, o bool
	for _, c := range p.Claims {
		switch c.Typ {
		case "tid", "http://schemas.microsoft.com/identity/claims/tenantid":
			if !strings.EqualFold(c.Val, tenant) {
				return false
			}
			t = true
		case "oid", "http://schemas.microsoft.com/identity/claims/objectidentifier":
			if !strings.EqualFold(c.Val, owner) {
				return false
			}
			o = true
		case "idtyp":
			if c.Val == "app" {
				return false
			}
		}
	}
	return t && o
}

func dashboard(owner, tenant string) http.Handler {
	upstream, _ := url.Parse("http://127.0.0.1:42641")
	return dashboardProxy(owner, tenant, upstream)
}

func dashboardProxy(owner, tenant string, upstream *url.URL) http.Handler {
	runs := newManualChat(upstream)
	proxy := &httputil.ReverseProxy{
		Rewrite: func(req *httputil.ProxyRequest) {
			req.SetURL(upstream)
			req.Out.Host = upstream.Host
			for k := range req.Out.Header {
				lower := strings.ToLower(k)
				if strings.HasPrefix(lower, "x-ms-") || strings.HasPrefix(lower, "x-forwarded-") ||
					lower == "forwarded" || lower == "cookie" || lower == "x-original-url" {
					req.Out.Header.Del(k)
				}
			}
			if req.In.Header.Get("Origin") != "" {
				req.Out.Header.Set("Origin", upstream.String())
			}
		},
		ModifyResponse: dashboardResponse,
		ErrorLog:       log.New(io.Discard, "", 0),
		ErrorHandler: func(w http.ResponseWriter, _ *http.Request, _ error) {
			http.Error(w, "Gateway is not ready.", http.StatusServiceUnavailable)
		},
	}
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Cache-Control", "no-store")
		if !authorized(r.Header, owner, tenant) {
			http.Error(w, "Owner sign-in required.", http.StatusUnauthorized)
			return
		}
		if origin := r.Header.Get("Origin"); origin != "" && !strings.EqualFold(origin, "https://"+r.Host) {
			http.Error(w, "Origin not allowed.", http.StatusForbidden)
			return
		}
		automation := os.Getenv("MARKETEDGE_OWNER_AUTOMATIONS") == "1" && automationMutation(r)
		if automation && (len(r.Header.Values("Origin")) != 1 || r.Header.Get("Origin") == "") {
			http.Error(w, "Origin required for automation operations.", http.StatusForbidden)
			return
		}
		// Native cron management is the only owner write surface beyond pairing.
		// General configuration and local administration remain console-only.
		if r.Method != http.MethodGet && r.Method != http.MethodHead &&
			!(r.Method == http.MethodPost && (r.URL.Path == "/pair" || r.URL.Path == "/api/pair")) && !automation {
			http.Error(w, "Console operation required.", http.StatusForbidden)
			return
		}
		if os.Getenv("MARKETEDGE_OWNER_COMMANDS") == "1" && r.Method == http.MethodGet && r.URL.Path == "/ws/chat" &&
			r.Header.Get("Origin") != "" && strings.EqualFold(r.Header.Get("Upgrade"), "websocket") &&
			len(r.URL.Query()["agent"]) == 1 && marketFor(r.URL.Query().Get("agent")) != "" {
			runs.ServeHTTP(w, r)
			return
		}
		proxy.ServeHTTP(w, r)
	})
}

func main() {
	server := http.Server{
		Addr: ":8080", Handler: dashboard(strings.ToLower(os.Getenv("MARKETEDGE_ACA_OWNER_OID")),
			strings.ToLower(os.Getenv("MARKETEDGE_ACA_TENANT_ID"))),
		ReadHeaderTimeout: 10 * time.Second, IdleTimeout: 90 * time.Second, MaxHeaderBytes: 65536,
		ErrorLog: log.New(io.Discard, "", 0),
	}
	if err := server.ListenAndServe(); err != http.ErrServerClosed {
		log.Fatal("Dashboard edge listener stopped.")
	}
}
