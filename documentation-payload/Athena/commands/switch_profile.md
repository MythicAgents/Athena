+++
title = "switch-profile"
chapter = false
weight = 10
hidden = false
+++

## Summary
Switch the agent's active compiled-in C2 profile by name or 0-based index without re-checking in.

- Needs Admin: False
- Built-in: True
- Version: 1
- Author: @checkymander

### Arguments

#### profile

- Description: Target C2 profile name (`http`, `websocket`, `github`, `discord`, `smb`, `zoom`) or 0-based index reported by `list-profiles`.
- Required Value: True
- Default Value: None

## Usage

```
switch-profile websocket
switch-profile 1
switch-profile {"profile": "github"}
switch-profile {"index": 0}
```

## MITRE ATT&CK Mapping

- T1071
- T1008

## Detailed Summary

`switch-profile` transitions the running agent to another C2 profile already compiled into the payload without performing a second `checkin` request; `AthenaCore` reuses the existing Callback UUID and enters the target profile's beacon loop directly. The switch confirmation JSON (`previous_index`, `previous_profile`, `active_index`, `active_profile`, `switched`) is queued before stopping the current beacon, so it is delivered over the newly activated profile. If the selector already refers to the active profile, the command returns `switched: false` without interrupting the active beacon.
