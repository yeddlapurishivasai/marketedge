package main

import (
	"encoding/base64"
	"encoding/json"
	"io"
	"log"
	"net/http"
	"net/http/httputil"
	"net/netip"
	"net/url"
	"os"
	"regexp"
	"strings"
	"time"
)

var guid = regexp.MustCompile(`^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$`)
var originPattern = regexp.MustCompile(`^https://mec(0[1-9]|[1-9][0-9]+)?\.[a-z0-9-]+\.centralindia\.azurecontainerapps\.io$`)

// Only the ACA Easy Auth ingress may reach this listener. It replaces the X-MS identity headers.
func isOwner(h http.Header, tenant, owner string) bool {
	if len(h.Values("X-MS-CLIENT-PRINCIPAL-ID")) != 1 || !strings.EqualFold(h.Get("X-MS-CLIENT-PRINCIPAL-ID"), owner) ||
		len(h.Values("X-MS-CLIENT-PRINCIPAL")) != 1 {
		return false
	}
	encoded := h.Get("X-MS-CLIENT-PRINCIPAL")
	if len(encoded) > 32768 {
		return false
	}
	data, err := base64.StdEncoding.DecodeString(encoded)
	if err != nil {
		return false
	}
	var principal struct {
		Provider string `json:"auth_typ"`
		Claims   []struct{ Typ, Val string }
	}
	if json.Unmarshal(data, &principal) != nil || principal.Provider != "aad" {
		return false
	}
	var tenantOK, ownerOK bool
	for _, c := range principal.Claims {
		switch c.Typ {
		case "tid", "http://schemas.microsoft.com/identity/claims/tenantid":
			if !strings.EqualFold(c.Val, tenant) {
				return false
			}
			tenantOK = true
		case "oid", "http://schemas.microsoft.com/identity/claims/objectidentifier":
			if !strings.EqualFold(c.Val, owner) {
				return false
			}
			ownerOK = true
		case "idtyp":
			if !strings.EqualFold(c.Val, "user") {
				return false
			}
		}
	}
	return tenantOK && ownerOK
}

func gateway(origin, tenant, owner string, upstream *url.URL) http.Handler {
	host := strings.TrimPrefix(origin, "https://")
	proxy := httputil.ReverseProxy{
		Rewrite: func(p *httputil.ProxyRequest) {
			p.SetURL(upstream)
			p.Out.Host = host
			h := p.Out.Header
			for key := range h {
				name := strings.ToLower(key)
				if strings.HasPrefix(name, "x-") || strings.HasPrefix(name, "cf-") ||
					strings.HasPrefix(name, "tailscale-") || name == "authorization" || name == "remote-user" {
					h.Del(key)
				}
			}
			h.Del("Cookie")
			for _, cookie := range p.In.Cookies() {
				if !strings.HasPrefix(strings.ToLower(cookie.Name), "appserviceauth") {
					p.Out.AddCookie(cookie)
				}
			}
			h.Set("X-Mec-User", "mec-owner")
			h.Set("X-Forwarded-Host", host)
			h.Set("X-Forwarded-Proto", "https")
			h.Set("X-Forwarded-For", clientIP(p.In.Header))
		},
		ErrorHandler: func(w http.ResponseWriter, _ *http.Request, _ error) {
			log.Print("Gateway request failed")
			http.Error(w, "Gateway unavailable", http.StatusBadGateway)
		},
	}
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Host != host || r.Header.Get("X-Forwarded-Proto") != "https" ||
			!isOwner(r.Header, tenant, owner) || clientIP(r.Header) == "" {
			http.Error(w, "Access denied", http.StatusForbidden)
			return
		}
		if r.Header.Get("Upgrade") != "" || (r.Method != http.MethodGet && r.Method != http.MethodHead) {
			if len(r.Header.Values("Origin")) != 1 || r.Header.Get("Origin") != origin {
				http.Error(w, "Invalid origin", http.StatusForbidden)
				return
			}
		}
		proxy.ServeHTTP(w, r)
	})
}

func clientIP(h http.Header) string {
	// ACA appends the actual caller as the last entry; earlier entries are untrusted.
	entries := strings.Split(strings.Join(h.Values("X-Forwarded-For"), ","), ",")
	ip, err := netip.ParseAddr(strings.TrimSpace(entries[len(entries)-1]))
	if err != nil || !ip.Unmap().IsGlobalUnicast() {
		return ""
	}
	return ip.Unmap().String()
}

func main() {
	origin, tenant, owner := os.Getenv("MEC_ORIGIN"), os.Getenv("MEC_TENANT"), os.Getenv("MEC_OWNER")
	if !originPattern.MatchString(origin) || !guid.MatchString(tenant) || !guid.MatchString(owner) {
		log.Fatal("Required gateway configuration is invalid")
	}
	upstream := &url.URL{Scheme: "http", Host: "127.0.0.1:18789"}
	// Replica probes use a separate, unpublished port and never forward client requests.
	probes := http.NewServeMux()
	client := http.Client{Timeout: 3 * time.Second}
	probes.HandleFunc("GET /readyz", func(w http.ResponseWriter, r *http.Request) {
		res, err := client.Get(upstream.String() + "/readyz")
		if err != nil {
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		defer res.Body.Close()
		if res.StatusCode != http.StatusOK {
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		io.WriteString(w, "ready")
	})
	go func() {
		s := &http.Server{Addr: ":8081", Handler: probes, ReadHeaderTimeout: 5 * time.Second}
		log.Fatal(s.ListenAndServe())
	}()
	s := &http.Server{Addr: ":8080", Handler: gateway(origin, tenant, owner, upstream), ReadHeaderTimeout: 10 * time.Second}
	log.Fatal(s.ListenAndServe())
}
