---
description: Run JunimoServer from a GOG copy of Stardew Valley, without a Steam account or a Steam download.
---

# GOG Setup

The server can run from the Linux GOG build of Stardew Valley instead of the Steam one. It signs in to GOG through [Comet](https://github.com/imLinguin/comet), an open source stand-in for the GOG Galaxy service. It never signs in to Steam.

::: warning Experimental
Sign-in, the lobby and the invite code are verified against the real GOG build. Comet is unofficial, and GOG can change its service at any time.
:::

## What You Need

- Docker with Compose 2.24 or newer. The server image is built on your machine, because the published one is compiled against the Steam build of the game.
- The **Linux** offline installer of Stardew Valley 1.6 (`stardew_valley_*.sh`), from your library on gog.com. The Windows version does not work.
- A GOG account for the server, **different from every player's**. An account cannot join a lobby it already hosts: GOG answers "lobby is full" and the game shows nothing. Players can use the GOG or the Steam version of the game; both join with the `G` code.

## 1. Get the Source

```sh
git clone <repository-url> junimoserver
cd junimoserver
cp .env.example .env
```

## 2. Add the Game

Create a `gog-game` folder and put the installer in it. You don't need to run it. An already installed Linux copy (the folder with `start.sh` and `game/`) works too.

## 3. Add the GOG Login

Comet reads the login that the [Heroic Games Launcher](https://heroicgameslauncher.com/) saves. Sign in to GOG in Heroic with the server's account, then copy its `gog_store/auth.json` into a `gog-auth` folder:

| System | Heroic's file |
|--------|---------------|
| Linux | `~/.config/heroic/gog_store/auth.json` |
| Linux (Flatpak) | `~/.var/app/com.heroicgameslauncher.hgl/config/heroic/gog_store/auth.json` |
| Windows | `%APPDATA%\heroic\gog_store\auth.json` |

::: danger Keep auth.json private
It gives access to the GOG account. `gog-auth/` and `gog-game/` are ignored by Git; don't move their contents elsewhere in the repository.
:::

## 4. Configure

Add to `.env`:

```sh
COMPOSE_FILE=docker-compose.gog-linux.yml   # Docker Desktop: docker-compose.gog.yml
API_KEY=a_long_random_value
```

`docker-compose.gog-linux.yml` also publishes a small UDP range (24700-24731) that the Galaxy SDK is confined to, so players can reach the server directly. Docker Desktop rewrites outgoing ports, so the range has no effect there.

`STEAM_USERNAME` and `STEAM_PASSWORD` stay empty.

## 5. Start

```sh
docker compose up -d --build
```

The first start builds the image and copies the game, which takes a while. Then check the connection and get the invite code:

```sh
docker compose exec server gog-doctor
```

The code starts with "G". GOG and Steam players both join with it, over Galaxy P2P.

## Mods

Put mod folders in `mods/` and restart the server. With `COMPOSE_FILE` set, Compose does not load `docker-compose.override.yml` by itself; append it to the list if you use one (separated by `:`, or `;` on Windows).

Leave out mods that host or automate a server (Always On Server, AutoLoadGame, Unlimited Players): JunimoServer already does their job. See [Mod Support](/features/mods).

## Updating

```sh
git pull
docker compose up -d --build
```

For a new game version, replace the installer in `gog-game/`. The server notices the change and copies the game again.

## If the Invite Code Does Not Work

`docker compose exec server gog-doctor` checks each stage (login file, network, Comet, sign-in, lobby, NAT) and names the one that fails. Its messages are in Portuguese.

The server recovers by itself from a lost connection, a crashed Comet or a boot without internet. The lobby is a new one each time, so **the invite code changes**. An expired or revoked login needs a fresh `auth.json` from Heroic, followed by `docker compose restart`.

To test joining without the game, run `gog-doctor --join <code>` from another installation signed in with another GOG account.

If the server refuses to start, its log names the reason: `gog-game` holds the Steam version or an incomplete copy of the game, or the image was built for another store (`GAME_STORE`), which `docker compose up -d --build` fixes.
