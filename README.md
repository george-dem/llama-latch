<img src="docs/logo.svg" width="72" alt="">

# Latch

**Choose which apps can use your local Ollama models.** A small Windows app that shows which programs are using
[Ollama](https://ollama.com) and lets you switch each one on or off, for every model or just some. Your apps need no changes.

![Latch showing which apps use Ollama](docs/screenshot.png)

## What it does

- **Per app**: turn an app off and it can't use Ollama. A request it is running at that moment stops too.
- **Per model**: block a model for every app, or only for some, and see who uses it.
- **New apps**: ask you, allow or block.
- **Usage**: requests and AI time per app and model. Prompts and answers are never saved.
- **Free the GPU** unloads the model. **Block all** also stops every app from using it.
- Click an app's picture to choose your own.
- Runs in the tray.

![The Models page](docs/models.png)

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
