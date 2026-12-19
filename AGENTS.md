# Repository Instructions

## GitOps Workflow (Flux CD)

- This is a **GitOps repository** reconciled by **Flux CD** from the `master` branch.
- **Commit and push changes to apply them:** Whenever you make a requested change or need an update applied to the cluster, commit the modified files and `git push` to `origin/master` so Flux reconciles them — do not leave requested changes sitting uncommitted or unpushed unless the user explicitly asks not to commit or push.
- **Git is the source of truth:** Make cluster changes by editing manifests in this repo (`kubernetes/`, `talos/`) rather than relying on ad-hoc `kubectl apply`/`kubectl edit` mutations. Only run imperative `kubectl` commands for diagnostics, triggering Flux reconciliation, or one-off operational steps Flux cannot perform automatically (for example, deleting an immutable resource so Flux can recreate it).

## Git Hygiene

- **Stage only the files you intentionally changed.** Never run `git add -A` or `git add .`, as the working tree may contain unrelated WIP or untracked files.
- Use conventional commit messages (e.g., `feat(app): ...`, `fix(app): ...`, `chore(gpu): ...`).
- Never commit unencrypted secrets, kubeconfigs, or private keys (see `.sops.yaml` and `.gitignore`).
