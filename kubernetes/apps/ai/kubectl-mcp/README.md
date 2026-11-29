# kubectl MCP for Hermes

Adapted from [bjw-s-labs/home-ops](https://github.com/bjw-s-labs/home-ops/tree/main/kubernetes/apps/ai/kubectl-mcp).

`kubectl-mcp-server` 2.0.0 serves Streamable HTTP at
`http://kubectl-mcp.ai.svc.cluster.local:8000/mcp`. The image is pinned by digest.
The service is internal and headless: DNS returns the pod address directly,
avoiding this cluster's DSR service-reply issue.

The listener binds only to its pod IP, supplied by the Downward API; it does not
listen on loopback. `MCP_ALLOWED_HOSTS` contains only the service hostname, with
and without port 8000. FastMCP treats that list as additional hosts and implicitly
accepts localhost Host headers; the pod-IP bind prevents actual localhost socket
connections without patching the upstream library.

Cilium permits inbound port 8000 only from Hermes pods in `ai`. The server's
egress labels permit cluster DNS and the Kubernetes API. No public HTTPRoute is
created. The internal connection uses the network policy as its access boundary,
matching the reference deployment's unauthenticated MCP transport.

The dedicated `kubectl-mcp-readonly` service account has aggregated Kubernetes
view access and explicit get/list/watch permissions for cluster diagnostics and
operator resources. Core Secrets and pod exec are excluded. The server also
runs with `--read-only`, which hides and blocks modifying tools. It runs as
10001:10001 with a read-only root filesystem and writable ephemeral home/tmp.
Hermes does not receive the service account token or a kubeconfig.

The default Hermes profile on its persistent volume contains:

```yaml
mcp_servers:
  kubectl:
    url: http://kubectl-mcp.ai.svc.cluster.local:8000/mcp
    transport: streamable-http
    lazy: true
    connect_timeout: 30
    timeout: 60
    resources:
      enabled: false
    prompts:
      enabled: false
```

This is profile configuration, alongside the existing Sonarr and Shoko servers;
it is not pinned in the machine-level managed overlay. Add the same entry to
other profiles when needed. New sessions load it; `/reload-mcp` updates an open
session. The gateway also reconciles MCP configuration during housekeeping.

The app directory is discovered automatically by the ArtifactGenerator. Its Flux
Kustomization consumes the resulting `kubectl-mcp` ExternalArtifact.

Validation: Kustomize builds, Helm rendering, and server-side dry runs passed.
Hermes initialized the MCP connection and discovered 16 read-only tools. Calls
from its pod listed `node/alpha`, the AI namespace's pods, and its Flux
Kustomizations. RBAC checks allowed pod/node reads and denied Secret listing,
workload creation/deletion, and pod exec. Gateway housekeeping registered
`kubectl` alongside `sonarr` and `shoko` without restarting the agent.
