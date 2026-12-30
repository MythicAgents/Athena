function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(Array.isArray(data)){
            if(data.length === 0){
                return {"plaintext": "No active TCP links."};
            }
            let rows = [];
            for(let i = 0; i < data.length; i++){
                let link = data[i];
                rows.push({
                    "link_id": {"plaintext": link.link_id || ""},
                    "hostname": {"plaintext": link.hostname || ""},
                    "port": {"plaintext": link.port !== undefined ? String(link.port) : ""},
                    "linked_agent_id": {"plaintext": link.linked_agent_id || ""},
                    "connected": {"plaintext": link.connected !== undefined ? String(Boolean(link.connected)) : ""},
                });
            }
            return {
                "table": [{
                    "headers": [
                        {"plaintext": "link_id", "type": "string"},
                        {"plaintext": "hostname", "type": "string"},
                        {"plaintext": "port", "type": "string"},
                        {"plaintext": "linked_agent_id", "type": "string", "fillWidth": true},
                        {"plaintext": "connected", "type": "string"},
                    ],
                    "rows": rows,
                    "title": "Active TCP Links",
                }]
            };
        }
        if(data && typeof data === "object"){
            if(data.error && data.action === undefined){
                return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
            }
            return {
                "table": [{
                    "headers": [
                        {"plaintext": "action", "type": "string"},
                        {"plaintext": "hostname", "type": "string"},
                        {"plaintext": "port", "type": "string"},
                        {"plaintext": "link_id", "type": "string"},
                        {"plaintext": "linked_agent_id", "type": "string", "fillWidth": true},
                        {"plaintext": "success", "type": "string"},
                    ],
                    "rows": [{
                        "action": {"plaintext": data.action || ""},
                        "hostname": {"plaintext": data.hostname || ""},
                        "port": {"plaintext": data.port !== undefined ? String(data.port) : ""},
                        "link_id": {"plaintext": data.link_id || ""},
                        "linked_agent_id": {"plaintext": data.linked_agent_id || ""},
                        "success": {"plaintext": data.success !== undefined ? String(Boolean(data.success)) : ""},
                    }],
                    "title": "TCP Link Result",
                }]
            };
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
