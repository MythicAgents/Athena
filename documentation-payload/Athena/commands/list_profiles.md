+++
title = "list-profiles"
chapter = false
weight = 10
hidden = false
+++

## Summary
List C2 profiles compiled into the agent and indicate which profile is active.
  
- Needs Admin: False  
- Built-in: True
- Version: 1  
- Author: @checkymander  

### Arguments

None

## Usage

```
list-profiles
```


## Detailed Summary

Returns a JSON array of compiled-in profiles with their 0-based `index`, stable `name`, and `active` flag. Use these indices or names with `switch-profile`.
