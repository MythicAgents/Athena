+++
title = "portfwd"
chapter = false
weight = 10
hidden = false
+++

## Summary
Forwards TCP connections from a local port to a remote destination
  
- Needs Admin: False  
- Version: 1  
- Author: @checkymander  

### Arguments
#### port

- Description: The port to listen for traffic on
- Required Value: True  
- Default Value: None  
#### destination

- Description: The destination to redirect traffic to <host:port>
- Required Value: True  
- Default Value: None  

## Usage

```
portfwd -port 445 -destination 8445
```

## Detailed Summary
