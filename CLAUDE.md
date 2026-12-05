# Foreman

See [README.md](README.md) for the layout (`api/`, `ui/`, `daemon/`) and local development.

## Production

Foreman is live at https://foreman.vanbassum.com. It runs from the
[strato-stack](https://github.com/vanBassum/strato-stack) repository, the owner's homelab stack.
In a Foreman session that repository is checked out next to this one, as `../strato-stack`.

- Foreman's own stack: `strato-stack/stacks/foreman/` (`foreman-compose.yml`, `Caddyfile`).
- Sign-in: Authentik, provider from `strato-stack/stacks/authentik/blueprints/96-foreman.yaml`.
  Only Authentik admins, plus whoever the owner grants Foreman in Portal (vanbassum.com), can sign in.
- App hosts `*.foreman.vanbassum.com` go through Traefik with TLS passthrough to Caddy (`foreman-apps`).
  Caddy gets a certificate per host on demand, after asking `GET /api/forward/certificate`.
  Traefik can't do this itself: it only has the HTTP challenge, so no wildcard certificates.

strato-stack holds every stack on the server, not just Foreman's. Change only what your work needs.
Its `.env.secrets` is encrypted with transcrypt. Without the passphrase it stays ciphertext:
don't edit it, and ask the owner when a secret has to change.

## Deploying

**Code changes** deploy themselves. A push to `main` of BabaProjects/foreman builds
`ghcr.io/babaprojects/foreman-api:main` and `ghcr.io/babaprojects/foreman-ui:main`
(`.github/workflows/`). Watchtower on the server picks the new images up within about 5 minutes.
The packages are public, because the server has no GHCR login.

**Stack changes** (compose, Caddyfile, Authentik blueprint, env) go through strato-stack:

1. Commit and push the change to strato-stack `main`.
2. On the server (`ssh vanbassum.com`, repository in `/opt/strato-stack`), check `git status` first.
   `.env.secrets` often shows a diff that is only ciphertext; anything else, stop and ask the owner.
3. `git reset --hard origin/main`, then `make up stack=foreman` (or the stack you changed).

Work on the server only when the owner asked for a deploy. When in doubt, prepare the
strato-stack change and leave the rollout to the owner.
