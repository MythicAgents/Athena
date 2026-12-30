+++
title = "shell"
chapter = false
weight = 10
hidden = false
+++

## Summary
Spawns an interactive shell attached to a real pseudo-terminal:
- **Windows**: ConPTY (`CreatePseudoConsole`)
- **Linux / macOS**: POSIX PTY (`openpty` + `posix_spawnp`)
- **Fallback**: Automatically falls back to raw byte-stream pipes when PTY allocation is unavailable on the host (for example, Windows versions older than 1809 or restricted containers without `/dev/pts`).

Defaults to the local OS shell (`ComSpec`/`cmd.exe` on Windows, `$SHELL` or `/bin/zsh`/`/bin/bash`/`/bin/sh` on Unix) when `shell` is omitted.
  
- Needs Admin: False  
- Version: 1  
- Author: @checkymander  

### Arguments
#### shell

- Description: Path to an executable to run (defaults to the OS shell when omitted)
- Required Value: False  
- Default Value: `""`  

#### cols

- Description: Initial terminal width in columns (1–1000)
- Required Value: False  
- Default Value: `120`  

#### rows

- Description: Initial terminal height in rows (1–1000)
- Required Value: False  
- Default Value: `30`  


## Usage

```
shell
shell {"shell": "powershell.exe", "cols": 120, "rows": 30}
shell {"shell": "/bin/bash", "cols": 100, "rows": 40}
```

## Notes

- Supports Mythic interactive UI line endings (`LF`, `CR`, `CRLF`, and `None`). On PTY/ConPTY sessions, `\r\n` and `\n` are normalized to `\r` so Enter submits commands without double newlines, and inputs without a line ending are passed through verbatim.
- Control keys (`Ctrl+C`, `Ctrl+D`, `Ctrl+Z`, `Tab`, `Escape`, etc.) are forwarded as raw control bytes.
- Active sessions can be ended with the interactive Exit button or canceled via `job-kill`.

## MITRE ATT&CK Mapping

- T1059
- T1059.004  

## Detailed Summary

Spawn an interactive PTY/ConPTY shell session with the target OS shell or a specified executable.
