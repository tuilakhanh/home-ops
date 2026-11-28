# Hermes

Adapted from [bjw-s-labs/home-ops](https://github.com/bjw-s-labs/home-ops/tree/main/kubernetes/apps/ai/hermes).

- Webapp: <https://hermes.tuilakhanh.id.vn>
- Dashboard: <https://hermes-dash.tuilakhanh.id.vn>

Both endpoints use `envoy-internal`, require LAN/VPN access, and authenticate
through the existing Kanidm instance. The `hermes_admins` group grants full agent
and terminal access; its managed membership is in `app/groups.yaml`.

The pinned upstream `nousresearch/hermes-agent:v0.23.5` image runs the gateway
and dashboard with s6 as UID/GID 10000. Kubernetes API credentials are not mounted.
The terminal backend runs inside the Hermes container.

The StatefulSet retains `data-hermes-0`, a 50 GiB `miroir-local` PVC mounted at
`/opt/data`. Kopiur takes daily snapshots into the existing Cloudflare repository.
`KOPIUR_ON_MISSING_SNAPSHOT: Continue` permits the initial empty-volume bootstrap.
After the first successful backup, set it to `Fail` to require recovery from a
snapshot when provisioning a replacement volume.

`app/resources/config.yaml` is a read-only infrastructure overlay. Profile
configuration, model credentials, sessions, tools, and workspaces remain on the
PVC. Configure a model provider and credentials in the dashboard after signing
in; no API keys are embedded in these manifests. This installation does not
require the reference deployment's Agent Gateway, SearXNG, or forge toolkit.

Profile-only settings such as `providers`, `secrets.command`, and
`skills.external_dirs` belong in the profile's persistent `config.yaml`, not the
managed overlay. See the reference README for the upstream ownership limitation.

## sub2api provider

The default persistent profile has a `sub2api` provider. In the dashboard, open
[Keys](https://hermes-dash.tuilakhanh.id.vn/env), scroll to **Custom Keys**, and
add `SUB2API_API_KEY`. Enter the API key value and save it. Then open
[Models](https://hermes-dash.tuilakhanh.id.vn/models), click **Change** beside the
main model, and choose an available GPT model from sub2api. The key is stored by Hermes on
the PVC, outside Git. The standalone dashboard has different navigation from
the desktop app's Settings → Providers → Custom Endpoints screen.

The profile's provider configuration is:

```yaml
providers:
  sub2api:
    name: sub2api
    api: https://cliproxy.sunsilk.id.vn/v1
    transport: codex_responses
    discover_models: true
    key_env: SUB2API_API_KEY
```

The HTTPS hostname routes to the existing sub2api application despite its name.
This endpoint was verified from the Hermes pod; the `sub2api-app` ClusterIP timed
out at setup. Add this provider to each new profile that should use it.

The ArtifactGenerator automatically discovers the Hermes directory. The `hermes`
Flux Kustomization consumes its ExternalArtifact and the shared StatefulSet
Kopiur component.
