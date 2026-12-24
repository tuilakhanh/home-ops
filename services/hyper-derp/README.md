# Hyper-DERP (NAS `podman-compose`)

Standalone `podman-compose` stack deployed to `/root/hyper-derp` on the NixOS NAS (`192.168.1.36`).

## Components

- **`hyper-derp`** (`ghcr.io/hyper-derp/hyper-derp:0.3.0`): DERP relay with `io_uring` (`DEFER_TASKRUN`) + `kTLS` on port `3340/tcp` (`workers: 2`), Web UI on `192.168.1.36:8080`, Prometheus metrics + `/health` on `192.168.1.36:9100`.
- **`stun`** (`docker.io/coturn/coturn:alpine` in `--stun-only` mode, `network_mode: host`): RFC 5389 UDP STUN responder on `3478/udp` so Tailscale `netcheck` can measure latency to this DERP region and select it automatically.
- **`acme`** (`docker.io/neilpang/acme.sh:latest`): Issues and auto-renews Let's Encrypt certificate for `derp.tuilakhanh.id.vn` via Cloudflare DNS-01, fixes ownership (`10001:10001`), and restarts `hyper-derp` via `/run/podman/podman.sock`.

## Prerequisites

- Host kernel module `tls` loaded (`modprobe tls`, persisted via `boot.kernelModules` in `nix/base.nix`).
- `.env` on NAS (`/root/hyper-derp/.env`, mode `0600`) with `CF_Token=<cloudflare-dns-api-token>`.
- Public DNS: `derp.tuilakhanh.id.vn` CNAME → `ip.tuilakhanh.id.vn` (DNS only / unproxied).
- Router port-forward:
  - External TCP `8443` → `192.168.1.36:3340` (DERP kTLS)
  - External UDP `3478` → `192.168.1.36:3478` (STUN for `tailscale netcheck`)

## Operations (on NAS)

```sh
cd /root/hyper-derp
podman-compose up -d
podman logs hyper-derp
podman exec hyper-derp hdcli show status
```
