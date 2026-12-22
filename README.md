# JunimoServer for GOG

![Stardew Valley](https://img.shields.io/badge/Stardew%20Valley-v1.6.15-34D058?style=flat-square&colorA=18181B) [![Original project](https://img.shields.io/badge/Original%20project-JunimoServer-34D058?style=flat-square&colorA=18181B)](https://github.com/stardew-valley-dedicated-server/server) [![License: MIT](https://img.shields.io/badge/License-MIT-34D058?style=flat-square&colorA=18181B)](LICENSE)

This is a fork of [JunimoServer](https://github.com/stardew-valley-dedicated-server/server), the [Stardew Valley](https://www.stardewvalley.net/) dedicated server created by [Julian Vallée](https://github.com/JulianVallee) and its contributors. It keeps your farm online 24/7 in Docker, without the game open on your computer.

The server is their work. This fork only adds support for the **GOG version** of the game, so you can host without Steam. Players join with an invite code, from GOG or Steam.

> **Note:** This fork is unofficial. If something about GOG does not work, please don't report it to the original project.

### Table of Contents

<!-- REGENERATE TOC: npx markdown-toc -i README.md -->

<!-- toc -->

- [Features](#features)
- [Set up the GOG server](#set-up-the-gog-server)
    - [What you need](#what-you-need)
    - [1. Download this project](#1-download-this-project)
    - [2. Add the game](#2-add-the-game)
    - [3. Add the GOG login](#3-add-the-gog-login)
    - [4. Create the settings file](#4-create-the-settings-file)
    - [5. Start the server](#5-start-the-server)
    - [6. Get the invite code](#6-get-the-invite-code)
- [Everyday use](#everyday-use)
- [If something goes wrong](#if-something-goes-wrong)
- [What was tested](#what-was-tested)
- [Steam version](#steam-version)
- [Documentation](#documentation)
- [Credits](#credits)
- [Support the author](#support-the-author)

<!-- tocstop -->

## Features

- **Always-On Hosting**: Keep your farm running 24/7 without needing to leave the game open.
- **Easy Management**: Control your server through a simple, web-based interface with admin capabilities.
- **Persistent Progress**: Protect your crops and ensure your farm continues to thrive, even when no one’s online.
- **Automatic Backups**: Regularly save your farm so you can easily restore it if something goes wrong.
- **Fully Customizable**: Change game modes, tweak settings, and optimize performance to fit your needs.
- **Mod-Friendly**: Supports SMAPI mods to enhance your Stardew Valley experience with customizations and extra content.

## Set up the GOG server

### What you need

- **Docker** with Compose 2.24 or newer: [Docker Desktop](https://www.docker.com/products/docker-desktop/) on Windows and macOS, or [Docker Engine](https://docs.docker.com/engine/install/) on Linux.
- **[Git](https://git-scm.com/downloads)**, to download this project.
- **The Linux installer of Stardew Valley 1.6** from your GOG library. You need the Linux one even on Windows, because the server runs on Linux inside Docker.
- **A GOG account for the server.** You can't play with this same account: GOG answers that the lobby is full. Each player needs another account, from GOG or Steam.
- **[Heroic Games Launcher](https://heroicgameslauncher.com/)**, to sign in to GOG once.

### 1. Download this project

```sh
git clone https://github.com/karensnb/JunimoServer_GoG.git
cd JunimoServer_GoG
mkdir gog-game
mkdir gog-auth
mkdir mods
```

When you finish the next steps, the folder will have these files:

```text
JunimoServer_GoG/
├── gog-game/
│   └── stardew_valley_....sh
├── gog-auth/
│   └── auth.json
├── mods/
└── .env
```

### 2. Add the game

1. Open your library on [gog.com](https://www.gog.com/) and choose Stardew Valley.
2. Download the offline installer for **Linux**. The file name looks like `stardew_valley_1_6_15_....sh`.
3. Put the file in the `gog-game` folder. You don't need to run it.

Keep only one installer in the folder.

### 3. Add the GOG login

1. Open Heroic and sign in to GOG with the **server's account**.
2. Find the `auth.json` file that Heroic created:

    | System | Location |
    |--------|----------|
    | Windows | `%APPDATA%\heroic\gog_store\auth.json` |
    | macOS | `~/Library/Application Support/heroic/gog_store/auth.json` |
    | Linux | `~/.config/heroic/gog_store/auth.json` |
    | Linux (Flatpak) | `~/.var/app/com.heroicgameslauncher.hgl/config/heroic/gog_store/auth.json` |

3. Copy it to the `gog-auth` folder.

> **Warning:** `auth.json` gives access to your GOG account. Never share it or upload it anywhere. Git ignores the `gog-auth` and `gog-game` folders.

### 4. Create the settings file

Copy `.env.example` to a new file named `.env`:

```sh
cp .env.example .env
```

Open `.env` and add these lines at the end. Use your own long password for `API_KEY`.

On Linux:

```sh
COMPOSE_FILE=docker-compose.gog-linux.yml
API_KEY=change_this_to_a_long_password
```

On Windows and macOS:

```sh
COMPOSE_FILE=docker-compose.gog.yml
API_KEY=change_this_to_a_long_password
```

Leave `STEAM_USERNAME` and `STEAM_PASSWORD` empty. To see the server's screen in the browser at `http://localhost:5800`, also fill in `VNC_PASSWORD` (up to 8 characters).

### 5. Start the server

```sh
docker compose up -d --build
```

The first start takes a few minutes, because it builds the server and copies the game.

### 6. Get the invite code

```sh
docker compose exec server gog-doctor
```

This command checks the connection and shows the invite code, which starts with **G**. Its messages are in Portuguese.

In the game, players choose **Co-op**, then **Enter Invite Code**, and type it.

## Everyday use

| What you want | What to do |
|---------------|------------|
| See the invite code | `docker compose exec server gog-doctor` |
| See the logs | `docker compose logs -f` |
| Restart | `docker compose restart` |
| Stop | `docker compose down` |
| Add mods | Copy them to `mods` and restart. Players need the same content mods. |
| Update this project | `git pull`, then `docker compose up -d --build` |
| Update the game | Replace the installer in `gog-game`, run `docker compose down`, then `docker compose up -d --build` |

The game saves when the day ends, so sleep in the game before you stop the server. Your farm is stored in a Docker volume. **Don't use `docker compose down -v`, because it deletes the farm.**

Don't add Always On Server, AutoLoadGame or Unlimited Players. JunimoServer already does what they do.

## If something goes wrong

Run `docker compose exec server gog-doctor` first. It shows which step failed and why.

| Problem | Reason | Solution |
|---------|--------|----------|
| The invite code stopped working | The server reconnected to GOG and the code changed | Get the new code with `gog-doctor` |
| GOG refuses the login | The login in `auth.json` expired | Sign in again in Heroic, copy the new `auth.json` and restart |
| Nothing happens when you enter the code | You are using the server's own GOG account | Use another GOG or Steam account |
| The server says the game is missing or incomplete | The installer is for Windows, or the download is damaged | Download the Linux installer again |

The server reconnects by itself when the internet or the GOG connection fails.

More details are in the [GOG guide](docs/admins/quick-start/gog.md).

## What was tested

With Stardew Valley 1.6.15 and Docker on Linux:

- Signing in to GOG, opening the lobby and getting the invite code.
- A Steam player joining with the G code, with mods, on the same computer as the server.
- Reconnecting after the GOG connection failed.

Not tested yet: Docker on Windows and macOS, players on another network, and players using a second GOG account.

## Steam version

If you own the game on Steam, use the [original project](https://github.com/stardew-valley-dedicated-server/server). It is ready to install and has its own [setup guide](https://docs.junimoserver.com/admins/quick-start/installation).

## Documentation

The original documentation also applies to this fork, except for the installation, updates and Steam login. Explore the [full documentation](https://docs.junimoserver.com/) to get started. Here's what you'll find:

- **[Getting Started](https://docs.junimoserver.com/admins/quick-start/installation):** Step-by-step instructions on setting up and managing your server.
- **[Server Guide](https://docs.junimoserver.com/players/):** Learn how to use and manage your server.
- **[Community](https://docs.junimoserver.com/community/getting-help):** Find out how to get involved and get help.

## Credits

- **[JunimoServer](https://github.com/stardew-valley-dedicated-server/server)**, by [Julian Vallée](https://github.com/JulianVallee) and [contributors](https://github.com/stardew-valley-dedicated-server/server/graphs/contributors). All the server features come from this project.
- **junimohost**, whose earlier work is also credited in the [license](LICENSE).
- **[Comet](https://github.com/imLinguin/comet)**, by [imLinguin](https://github.com/imLinguin), which connects the game to GOG without GOG Galaxy.
- **[Heroic Games Launcher](https://heroicgameslauncher.com/)**, used for the GOG login.
- **[SMAPI](https://smapi.io/)**, which loads the mods.
- **[Stardew Valley](https://www.stardewvalley.net/)**, by ConcernedApe. This project does not include the game. Please buy it.

This project uses the [MIT license](LICENSE), the same as the original.

## Support the author

These links go to the author of the original project.

JunimoServer is free and open-source, maintained in spare time. If it keeps your farm running and you'd like to give something back, donations help cover **server/hosting costs** and **development time** — entirely optional, always appreciated. 🌱

- **[GitHub Sponsors](https://github.com/sponsors/JulianVallee)** — monthly or one-time, 100% goes to development.
- **[Ko-fi](https://ko-fi.com/junimoserver)** — buy the project a coffee (one-time, PayPal or card).

Not in a position to donate? Starring the repo, reporting bugs, improving the docs, or helping others on [Discord](https://discord.gg/w23GVXdSF7) helps just as much.
