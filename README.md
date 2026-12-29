<img src="docs/logo.svg" width="72" alt="">

# Latch

**Decide which apps get to use your local AI.**

Any program on your PC can use [Ollama](https://ollama.com) without asking, and you only notice when the GPU gets busy. Latch shows you
who is using it and gives every app a simple switch: **block**, **ask me** or **allow**. Your apps need no changes.

![Latch showing a list of apps, each with a three-way switch](docs/screenshot.png)

## What you can do

- 🔴 **Block** an app. Whatever it was running stops right away.
- 🟠 **Ask me**: a small pop-up lets you decide when the app wants in.
- 🟢 **Allow** an app and let it work.
- 🧠 **Block a model** for every app, or only for some.
- 📊 **See who uses what**: requests and AI time per app and per model.
- 🎮 **Free the GPU** with one click before a game, or **block everything** at once.

It lives in the tray, follows your light or dark theme, and never saves your prompts or answers.

![The Models page, with the apps that use each model](docs/models.png)

## Install

1. Install [Ollama](https://ollama.com/download) if you don't have it. Latch needs 64-bit Windows 10 or 11.
2. Download the Windows zip from [Releases](https://github.com/george-dem/llama-latch/releases/latest), unpack it somewhere permanent
   and open `Latch.exe`. It isn't code-signed, so Windows may warn you the first time.
3. Turn **Latch on**. Ollama restarts once, and Latch then starts with Windows.

To uninstall, turn **Latch off** (this puts Ollama back as it was), quit it from the tray, then delete the folder and `%LOCALAPPDATA%\Latch`.

## How it works

Latch takes over Ollama's usual port (11434) and runs the real Ollama behind it on port 11439. It asks Windows which program opened each
connection, then passes the request on or refuses it.

Python, Node and similar programs are recognised by the script they run. If you keep your own projects in one folder, add it under
**Project folders** and everything inside each project counts as one app.

**Limits**

- It controls normal apps. It is not protection against malware: a program that knows port 11439 can go around it.
- A program that starts its own separate Ollama is not covered.
- Ollama's own tray app doesn't run while Latch is on, so Ollama may not update itself.
- Quitting Latch from the tray gives every app access again.

**Privacy**: rules and counts stay in `%LOCALAPPDATA%\Latch`. The only thing Latch itself contacts online is GitHub, to look for a newer version.

## For app developers

A refused request gets **HTTP 403** with the header **`X-Latch: blocked`** and this body:

```json
{"error": "Blocked by you in Latch: News Reader", "latch": "blocked", "reason": "app", "model": null}
```

`reason` is `app`, `all` (everything is blocked), `model` (only this model is blocked) or `pending` (the user hasn't answered yet).
All of them mean: pause, and don't restart Ollama. If Ollama itself is down, Latch answers 502 or 503 without that header.

`GET /latch/status?model=qwen3:8b` tells an app whether it may use that model, without loading it. Plain Ollama answers 404.

```json
{"latch": "1.0.0", "app": "News Reader", "access": "allowed", "blocked_models": [], "ollama_ready": true}
```

`access` is `allowed`, `blocked` or `pending`. Leave out `model` to ask about the app only.

## Build and test

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download) and, for the tests, Python 3.

    dotnet publish src -c Release -o app
    python tests\test_gate.py
    python tests\test_gate.py host
    python tests\test_takeover.py

The tests use spare ports and throwaway data. The last two need Ollama with a `qwen3` model installed; they don't load it.

For your own fork, put your address in `src/repo.txt` so the Updates button looks there.

## License

[MIT](LICENSE). Latch is an independent project, not made or endorsed by Ollama.
