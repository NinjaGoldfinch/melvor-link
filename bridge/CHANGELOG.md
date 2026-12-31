# The bridge's changelog

For the owner: what changes for whoever runs the bridge, newest first. It is never announced. It starts with 0.5.0; older versions are not written up. Changes not yet released stand under `## Unreleased`, which is renamed when the version is raised.

## 0.5.0

- `GET /card` gives the owner's status card to a program on the same server, on a loopback listener of its own.
- `MELVOR_BRIDGE_CARD_TOKEN` turns it on, and `MELVOR_BRIDGE_CARD_LISTEN` sets its address (default `127.0.0.1:8791`).
