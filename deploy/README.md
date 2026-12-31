# Releasing and deploying the bridge and the bot

A `v*` tag builds the bridge and the bot and publishes one GitHub release ([release.yml](../.github/workflows/release.yml)). It deploys nothing. Putting one of the two on the server is a second workflow that the owner starts by hand ([deploy.yml](../.github/workflows/deploy.yml)), and a deploy of one never touches the other. [docs/DESIGN.md](../docs/DESIGN.md#release-and-deploy) has the limits that are accepted with this.

A release is built and deployed on the runner with the label `proxmox`, which this repository shares with the owner's other repositories under one user. This repository's pull requests are built on `ngf-ci-ca1` instead, and a guard on the `proxmox` machine stops a branch's own workflow that names it ([docs/DESIGN.md](../docs/DESIGN.md#release-and-deploy)).

What is said here about the server's side was checked against `NinjaGoldfinch/ninja-actions` at commit 9d6ce2f on 2026-12-30. It was checked again on 2026-12-31 at that commit and on the default branch (0f5e653). Its `v1` tag can move.

"Setting up, once" is for the bridge. The bot has its own part, [The bot, once](#the-bot-once).

## Setting up, once

In this order. Run the server's commands as root, from a checkout of this repository unless a step says otherwise.

### 1. The user

A system user with no home and no login shell:

```sh
useradd --system --user-group --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin melvor-bridge
```

### 2. The environment file

Make it empty and readable by root only, then fill it in with an editor. [env.example](env.example) lists the variables.

```sh
install -d -m 0755 /etc/melvor-bridge
install -m 0600 -o root -g root /dev/null /etc/melvor-bridge/env
editor /etc/melvor-bridge/env
```

Leave `MELVOR_BRIDGE_LISTEN` out. The deploy's health address is fixed at `127.0.0.1:8790`, so another value makes every deploy fail its health check, and the first one has nothing to go back to.

### 3. The unit

Install and enable it. Do not start it: there is no program yet.

```sh
install -m 0644 -o root -g root deploy/melvor-bridge.service /etc/systemd/system/melvor-bridge.service
systemd-analyze verify /etc/systemd/system/melvor-bridge.service
systemctl daemon-reload
systemctl enable melvor-bridge.service
```

Before the first deploy, a complaint from `verify` that the `ExecStart` file is missing is expected.

### 4. The deploy key

First the settings of this repository on GitHub, all of them before the key is stored, in this order:

1. A rule for `main`: it changes only through a pull request, with no force push and no deletion. Without it, whoever can push a branch can push to `main`, and limiting the environment to `main` protects nothing.
2. An environment `prod`, with deployment branches and tags set to selected ones and exactly one rule: the branch `main`. No tag rule and no `refs/pull/*/merge`.
3. A rule for tags `v*`: only the owner creates, moves or deletes them.
4. Immutable releases on, so that the files and the tag of a published release cannot be changed.
5. A test of the environment's branch limit. `guard` refuses another branch first, so the test needs a copy of the workflow without it:
   - On a throwaway branch, with no pull request opened from it, change `deploy.yml` so that the job with the id `deploy` has no `needs: guard` and its only step is `run: echo reached`. Remove the `uses:` step with its `with:`.
   - Push the branch and start the workflow there: `gh workflow run deploy.yml --ref <branch> -f env=prod -f version=v0.0.0`.
   - Look at the `deploy` job itself (`deploy` is its id; GitHub lists it under its name, of the form `Deploy <version> to <env>`), not at the run's result, because `guard` fails on that branch anyway. GitHub must refuse the job because of the environment's rule, with no step run. If `echo` ran, the branch limit is wrong: do not store the key. With the runner's guard on, `echo` cannot run either way, so read the reason: it must say that the branch is not allowed to deploy to `prod`.
   - Delete the branch.

   Check that no repository secret is called `DEPLOY_SSH_KEY`.

Then, on your own machine, make a key for this service alone, without a passphrase because the action cannot type one. Store the private half as a secret of the environment and delete the file:

```sh
ssh-keygen -t ed25519 -N '' -C ci-melvor-bridge -f <file>
gh secret set DEPLOY_SSH_KEY --env prod --repo NinjaGoldfinch/melvor-link < <file>
rm <file>
```

In the same environment, set the variables `DEPLOY_HOST` (the server) and `DEPLOY_KNOWN_HOSTS` (the server's own host key line). Take that line from the server itself, or from the `prod` environment of another service of yours on it, never from an unchecked `ssh-keyscan`.

Last, on the server, as root, from a checkout of `ninja-actions`, with the one line of `<file>.pub` as the key:

```sh
infra/deploy-host-add.sh melvor-bridge --unit melvor-bridge.service --health-url http://127.0.0.1:8790/healthz --key '<public key>'
```

It refuses when the unit is not installed, and it refuses a key already used for another service. It gives `/srv/melvor-bridge` and `releases/` to the user `deploy`, lets the key run `ninja-deploy melvor-bridge` and nothing else, and lets `deploy` run `systemctl restart` and `status` for this unit only.

`infra/deploy-host-setup.sh` has already run on this server for another service. Do not run it again for this one: it replaces the installed `ninja-deploy` for every service on the server.

### 5. The first release

See [Release](#release), and watch the run: it cannot be tried before the first tag.

### 6. The first deploy

This repository's commit ids are 64 hex characters (SHA-256), not 40. `ninja-deploy` only copies the id from `version.json`, and GitHub takes a status on such a commit: v0.1.0 and v0.3.1 both have `prod/deployed` (seen on 2026-12-31).

See [Deploy and roll back](#deploy-and-roll-back), and watch this run too: it cannot be tried earlier either. Then, on the server, look at the unit and its log, among other things for a kill by the system call filter:

```sh
systemctl status melvor-bridge
journalctl -u melvor-bridge -n 50
```

If the first deploy fails, there is no release to go back to: it says `no previous release to roll back to`, `current` stays on the failed release and the unit keeps restarting. Stop it with `systemctl stop melvor-bridge`, or fix the cause.

## The hub's route

The hub's Discord route for `melvor-idle-2` must have mode `incident` or `ticket`. The bridge sends each open alert again every 20 minutes, and with `post` or `thread` each of those is posted. Check the mode before deploying 0.3.1 or a later version. A `board` route is fine too. Where an alert's first message was not delivered, its next renewal posts it.

## Release

The bridge and the bot have one version and one tag, and each has a changelog: [bridge/CHANGELOG.md](../bridge/CHANGELOG.md) for the owner and [bot/CHANGELOG.md](../bot/CHANGELOG.md) for the people who read the card. The bot's is announced in Discord when it is deployed. The bridge's never is.

1. In a pull request, raise `version` under `[workspace.package]` in the root `Cargo.toml` and the versions of `melvor-bridge` and `melvor-bot` in `Cargo.lock`, unless the version there has no tag yet.
2. In the same pull request, rename `## Unreleased` in each of the two changelogs that has lines to the new version, such as `## 0.6.0`. At least one of them needs a section for it.
3. Try the notes there. For version 0.6.0:

   ```sh
   scripts/release-changes.sh HEAD | scripts/release-notes.sh 0.6.0 bot/CHANGELOG.md bridge/CHANGELOG.md
   ```

4. Merge it, then tag that commit on `main` and push the tag:

   ```sh
   git switch main && git pull
   git tag v0.6.0
   git push origin v0.6.0
   ```

The run checks the whole repository, builds both programs, and publishes `melvor-bridge-x86_64-linux.tar.gz`, `melvor-bot-x86_64-linux.tar.gz` and `SHA256SUMS` as a release named `Bridge and bot 0.6.0`, marked as the latest. Its notes begin with a line for each program that says whether it changed since the tag before, so that you see which to deploy. A change to only tests or the changelog in a program's folder counts as a change too.

It never overwrites a release. A failed `release` job can be run again; delete a draft release that was left over by hand first.

A tag whose version has no section in either changelog, or with lines under `## Unreleased` in one, stops in the build, whoever made the tag. No release was made then: delete the tag, merge the fix and tag the new commit, or raise the version. A version is of the form 1.2.3: a tag with a suffix, such as `v0.6.0-rc.1`, can no longer be released.

## Deploy and roll back

On GitHub, under Actions, run `deploy` from `main` with the release's tag as `version` and one of these as `env`:

| `env` | Puts on the server | Commit status |
|---|---|---|
| `prod` | the bridge | `prod/deployed` |
| `prod-bot` | the bot | `prod-bot/deployed` |

Or:

```sh
gh workflow run deploy.yml --ref main -f env=prod -f version=v0.6.0
gh workflow run deploy.yml --ref main -f env=prod-bot -f version=v0.6.0
```

It refuses a tag that is not on `main`. The server unpacks the release, points `current` at it, restarts that program's unit alone and waits for its `/healthz` to give the new version. If that does not happen within 30 seconds, it puts the release before back. The ninja-admin panel reads the live version from the name of the deploy job, `Deploy <version> to <env>`, so do not change its form.

After the first good deploy of a commit with `prod-bot`, the job `announce` posts the version's section of `bot/CHANGELOG.md` to Discord, with a link to that file at the tag. It posts nothing when there is no section, or when that commit was deployed with `prod-bot` before, as in a rollback. A version that was skipped is not announced later. A failed post leaves the deploy as it is: run the failed job again to post.

To roll back, deploy an older tag. The server keeps the last five releases of each program. A rollback of the bridge to a version before 0.3.1 leaves the alerts that 0.3.1 opened with a 2-hour expiry and no renewal, so the hub closes them while they are still open in the game.

A release from before the bot, v0.4.0 or older, has no `melvor-bot` file: a `prod-bot` deploy of it fails before anything reaches the server.

The two programs of different versions work together. Deploy the bridge first when both change.

## The bot, once

In this order. Run the server's commands as root, in bash, from a checkout of this repository unless a step says otherwise. No token is typed in a command or shown.

### 1. The user

```sh
useradd --system --user-group --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin melvor-bot
```

### 2. The environment file

Make it readable by root only. [bot-env.example](bot-env.example) lists the variables. The tokens and the channel come in steps 6 and 7.

```sh
install -d -m 0755 /etc/melvor-bot
install -m 0600 -o root -g root /dev/null /etc/melvor-bot/env
printf 'MELVOR_BOT_CARD_URL=http://127.0.0.1:8791/card\n' >> /etc/melvor-bot/env
```

Leave `MELVOR_BOT_LISTEN` out: the deploy's health address is fixed at `127.0.0.1:8792`.

### 3. The unit

Install and enable it. Do not start it: there is no program yet.

```sh
install -m 0644 -o root -g root deploy/melvor-bot.service /etc/systemd/system/melvor-bot.service
systemd-analyze verify /etc/systemd/system/melvor-bot.service
systemctl --version
systemctl daemon-reload
systemctl enable melvor-bot.service
```

A complaint that the `ExecStart` file is missing is expected. The unit's pauses between restarts grow with systemd 254 or newer. An older one warns about `RestartSteps` and `RestartMaxDelaySec` in the log and keeps 60 seconds.

The unit refuses the private and link-local networks. Look at the server's name servers:

```sh
runuser -u melvor-bot -- grep '^nameserver' /etc/resolv.conf
```

If every address is loopback, there is nothing more to do. For one in a range of the unit's `IPAddressDeny`, allow that address, with it in place of `<address>`:

```sh
install -d -m 0755 /etc/systemd/system/melvor-bot.service.d
printf '[Service]\nIPAddressAllow=%s\n' '<address>' > /etc/systemd/system/melvor-bot.service.d/dns.conf
systemctl daemon-reload
```

A miss shows like this: `/healthz` answers and the deploy passes, but no card appears and the log repeats `Discord could not be reached for a new message. Trying again.`

### 4. The deploy key

On GitHub, make an environment `prod-bot` **before** the key is stored, with deployment branches and tags set to selected ones and exactly one rule: the branch `main`. GitHub otherwise makes it by itself, without limits. Then test its branch limit as in [the bridge's step 4](#4-the-deploy-key), with `-f env=prod-bot`.

On your own machine, make a key of its own. One key deploys one service, and the server refuses a key that another service uses.

```sh
ssh-keygen -t ed25519 -N '' -C ci-melvor-bot -f <file>
gh secret set DEPLOY_SSH_KEY --env prod-bot --repo NinjaGoldfinch/melvor-link < <file>
rm <file>
gh variable set DEPLOY_HOST --env prod-bot --repo NinjaGoldfinch/melvor-link --body '<the server>'
gh variable set DEPLOY_KNOWN_HOSTS --env prod-bot --repo NinjaGoldfinch/melvor-link --body '<the server host key line>'
```

The two variables have the same values as in `prod`.

The announcement uses the environment `announce` of [the mod's releases](../README.md#releasing-the-mod) and its secret. That environment must allow the branch `main`, or the `announce` job is refused after a good deploy. Running that one job again then posts.

### 5. The server's side

On the server, as root, from a checkout of `ninja-actions`, with the one line of `<file>.pub` as the key:

```sh
infra/deploy-host-add.sh melvor-bot --unit melvor-bot.service --health-url http://127.0.0.1:8792/healthz --key '<public key>'
```

### 6. The Discord side

1. In Discord's [developer portal](https://discord.com/developers/applications), make a new application for the bot and use it for nothing else. It is not the one of `/status`.
2. Under Installation allow **Guild Install** only, with the scope `bot`, and no User Install. Under Bot turn **Public Bot** off, so that only you can add it. Leave the Interactions Endpoint URL empty and register no command.
3. Add it to the server with its install link. If the portal refuses to turn Public Bot off while it has a default link, set the Install Link to None and make the address under OAuth2, URL Generator, with the scope `bot` (assumed, not tried).
4. Make one channel for the card. There, and in no other channel, give the bot **View Channel**, **Send Messages** and **Embed Links**. Give its role no permission of its own on the server. What `@everyone` may do counts for it too.
5. Copy the channel's id (Developer Mode on, right click on the channel) and, on the server:

   ```sh
   printf 'MELVOR_BOT_CHANNEL=%s\n' '<channel id>' >> /etc/melvor-bot/env
   ```

6. Under Bot, reset the token and copy it. On the server, run this, paste the token when it waits and press Enter:

   ```sh
   sed -i '/^MELVOR_BOT_DISCORD_TOKEN=/d' /etc/melvor-bot/env
   ( umask 077; read -rs t && [[ -n $t ]] && printf '\nMELVOR_BOT_DISCORD_TOKEN=%s\n' "$t" >> /etc/melvor-bot/env )
   ```

   `read -rs` shows nothing, and `printf` is part of the shell, so the token is in no program's arguments. Never add `set -x`.

### 7. The card's token

One token, made once and written to both files. Nothing shows it.

```sh
sed -i '/^MELVOR_BRIDGE_CARD_TOKEN=/d' /etc/melvor-bridge/env
sed -i '/^MELVOR_BOT_CARD_TOKEN=/d' /etc/melvor-bot/env
( umask 077; t=$(openssl rand -hex 32) && printf '\nMELVOR_BRIDGE_CARD_TOKEN=%s\n' "$t" >> /etc/melvor-bridge/env && printf '\nMELVOR_BOT_CARD_TOKEN=%s\n' "$t" >> /etc/melvor-bot/env )
```

### 8. The release

See [Release](#release).

### 9. The deploys

Deploy the bridge with `prod` first: its restart reads the card's token. Then deploy the bot with `prod-bot`. On the server:

```sh
systemctl status melvor-bridge melvor-bot
journalctl -u melvor-bot -n 50
```

The card appears in the channel once. If the first deploy of the bot fails, there is no release to go back to: stop it with `systemctl stop melvor-bot`, or fix the cause. The bridge is not affected.

### Restarts

After six restarts since the count was last reset, however far apart, the unit waits an hour before each further start. A deploy starts it at once. To start afresh, as root:

```sh
systemctl reset-failed melvor-bot
systemctl restart melvor-bot
```

### Replacing a token

- **The bot's token:** reset it under Bot in the portal, run the two commands of step 6.6, then `systemctl restart melvor-bot`.
- **The card's token:** run the commands of step 7, then `systemctl restart melvor-bridge` and after it `systemctl restart melvor-bot`.

### Turning the card off

Take **both** of the bridge's card lines out: with only the address left, the bridge does not start.

```sh
systemctl disable --now melvor-bot
sed -i '/^MELVOR_BRIDGE_CARD_TOKEN=/d;/^MELVOR_BRIDGE_CARD_LISTEN=/d' /etc/melvor-bridge/env
systemctl restart melvor-bridge
```

Then delete the card's message in Discord. A later `prod-bot` deploy starts the bot again. To turn the card on again, run step 7, `systemctl enable --now melvor-bot` and `systemctl restart melvor-bridge`.

## The Discord command, once

`/status` needs a release from v0.2.0. In this order.

1. **Make the application** in Discord's [developer portal](https://discord.com/developers/applications), one of its own: not the one `ninja-notify` uses. Under Installation allow **User Install** only, with the scope `applications.commands`, so nobody needs to add it to a server. Leave **Public Bot** on, or the other players cannot add it. Each player, the owner included, then adds it to their own account with its install link from that page.

2. **Put the public key and the ids in the environment file.** The public key is under General Information. A user id is copied in Discord with Developer Mode on (Settings, Advanced), by a right click on the user. Set the owner's id and one for every name in `MELVOR_BRIDGE_PLAYERS`, or the bridge does not start. None of these is a secret.

   ```sh
   editor /etc/melvor-bridge/env
   ```

   ```sh
   MELVOR_BRIDGE_DISCORD_PUBLIC_KEY=<public key>
   MELVOR_BRIDGE_DISCORD_OWNER=<the owner's Discord user id>
   MELVOR_BRIDGE_PLAYER_ALICE_DISCORD=<alice's Discord user id>
   ```

3. **Deploy** the release ([Deploy and roll back](#deploy-and-roll-back)). If it was deployed already, `systemctl restart melvor-bridge` reads the file. Then look at `systemctl status melvor-bridge`.

4. **Set the address.** Under General Information, set the Interactions Endpoint URL to `https://<host>/discord`, with the tunnel's host name. Discord checks it at once, and refuses it when the check fails. Cloudflare must not put Access or a challenge in front of `/discord`, and a rule that lets only the mod's `User-Agent` through must leave `/discord` out.

5. **Register the command**, with one request to Discord's API. Run it on your own computer, in bash. It needs the application's bot token (under Bot), which is a secret: it is read without showing it, is never typed in a command and is never given to the bridge. Fill in the application's id, paste the token when the command waits for it, and press Enter:

   ```sh
   ( read -rs t && printf 'Authorization: Bot %s\n' "$t" | curl -sS --fail-with-body -H @- -H 'Content-Type: application/json' -d '{"name":"status","description":"What your character is doing","type":1,"integration_types":[1],"contexts":[0,1,2]}' https://discord.com/api/v10/applications/<application id>/commands )
   ```

   The brackets run it in a shell of its own, so the token is gone with it. Never add `-v`, `--trace` or `set -x`: each prints the `Authorization` header. Then **reset the token** under Bot in the portal. Nothing needs the old one or the new one.

A rollback to a release before v0.2.0 makes Discord's checks of the address fail. Taking the public key and every id out of the environment file turns `/discord` off.

## Adding a player

Each other player has a name and a token of their own. Their alerts go nowhere for now ([docs/DESIGN.md](../docs/DESIGN.md#players)). This needs a release newer than v0.1.0, which ignores these variables and refuses the player's token.

On the server, as root. The example adds `alice`.

1. Make the token and add its line to the environment file:

   ```sh
   ( umask 077; t=$(openssl rand -hex 32) && printf '\nMELVOR_BRIDGE_PLAYER_ALICE_TOKEN=%s\n' "$t" >> /etc/melvor-bridge/env )
   ```

   `printf` is part of the shell, so the token is in no program's arguments, and it does not show on the screen. Nothing is written if no token was made. The line starts on a line of its own, and a blank line does no harm. Make every token with this same command, so that all have one length.

2. In the editor, set `MELVOR_BRIDGE_PLAYERS=alice`, or add `,alice` to the list that is there, with no spaces.

   With `/status` set up, add `MELVOR_BRIDGE_PLAYER_ALICE_DISCORD=<alice's Discord user id>` too, in this same edit as the name and before the restart. Once the Discord public key is set, the bridge does not start, for anyone, while a listed player has no id.

   ```sh
   editor /etc/melvor-bridge/env
   ```

3. Restart, and look at once. A wrong value stops the start, for the owner's alerts too, and the log names the variable.

   ```sh
   systemctl restart melvor-bridge
   systemctl status melvor-bridge
   journalctl -u melvor-bridge -n 20
   ```

4. Give the token and the `wss://` address to that person privately: never in a channel, a ticket or this repository, and never the owner's token. To read that one line back, which shows the token on the screen:

   ```sh
   grep '^MELVOR_BRIDGE_PLAYER_ALICE_TOKEN=' /etc/melvor-bridge/env
   ```

   They put both in the mod's settings file. For `/status`, they also add the application to their own account with its install link.

To remove a player, take the name out of the list (or remove the `MELVOR_BRIDGE_PLAYERS` line when it was the last one), delete the token's line and the `_DISCORD` line, and restart. A `_DISCORD` line of a name that is not listed is not read. Their mod is then refused and keeps trying about once a minute, which shows in the log as `A token was refused.`. A token line with a name that is not in the list is not read.

To replace a leaked token, delete its line, add a new one with the command of step 1 and restart.

## The log

On the server:

```sh
journalctl -u melvor-bridge
journalctl -u melvor-bridge -f
journalctl -u melvor-bot
```

## Changes made by hand

A deploy changes the program only. A change to [melvor-bridge.service](melvor-bridge.service) or to the environment file is made by hand. For the unit, install it again as in step 3, then run `systemctl daemon-reload` and `systemctl restart melvor-bridge`. After a change to `/etc/melvor-bridge/env`, run `systemctl restart melvor-bridge`. The same goes for [melvor-bot.service](melvor-bot.service) and `/etc/melvor-bot/env`, with `melvor-bot`.
