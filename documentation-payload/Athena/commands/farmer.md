+++
title = "farmer"
chapter = false
weight = 10
hidden = false
+++

## Summary
Farmer is a project for collecting NetNTLM hashes in a Windows domain

- Needs Admin: False  
- Version: 1  
- Author: @domchell, @checkymander  

### Arguments

#### port

- Description: The port to listen on  
- Required Value: False  
- Default Value: 7777

#### ssl

- Description: Serve HTTPS with a self-signed certificate, or the one given by thumbprint  
- Required Value: False  
- Default Value: False

#### thumbprint

- Description: SHA-1 thumbprint of a certificate with a private key in the personal store. Only used with ssl  
- Required Value: False  
- Default Value: None

#### auth

- Description: Authentication to ask the client for. `ntlm` catches NetNTLM hashes, `basic` catches cleartext credentials from prompted users  
- Required Value: False  
- Default Value: ntlm

## Usage

```
Farmer https://github.com/mdsecactivebreach/Farmer
    created by @domchell

Farmer is acts as a WebDAV server in order to catch NetNTLMv2 Authentication hashes from Windows clients.

The server will listen on the specified port and will respond to any WebDAV request with a 401 Unauthorized response. The server will then wait for the client to send the NTLMv2 authentication hash.

Running farmer again stops the server.

Usage: farmer [port] [-ssl] [-thumbprint <sha1>] [-auth ntlm|basic]
     
```

## MITRE ATT&CK Mapping

- T1187  
## Detailed Summary

Each connection gets its own random NTLM challenge, and the challenge shown with a capture is the one that hashcat needs. Captures are reported as they arrive with the source address, the user, the realm and, for NetNTLMv2, the client challenge and timestamp. The same account from the same address is only reported once per run. Unique captures are automatically recorded in Mythic's Credential Store (`hash` for NTLM, `plaintext` for Basic auth) and emit a warning alert (with webhook metadata excluding cleartext passwords).

Point `crop` at this listener with a UNC path such as `\\host@7777\share` so the WebClient service authenticates over WebDAV. WebDAV authentication does not request signing, which is what makes it the one worth relaying.

Windows clients reject a certificate they do not trust, so a self-signed listener only catches clients that ignore certificate errors. To catch the rest, import a certificate the target trusts and pass its thumbprint.
