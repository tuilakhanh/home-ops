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

The ArtifactGenerator automatically discovers the Hermes directory. The `hermes`
Flux Kustomization consumes its ExternalArtifact and the shared StatefulSet
Kopiur component.
