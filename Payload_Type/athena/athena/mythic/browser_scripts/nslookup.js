function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let joinList = function(list){
        return Array.isArray(list) ? list.join(", ") : "";
    };
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data) && data.error && data.query === undefined){
            return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
        }
        let entries = Array.isArray(data) ? data : [data];
        if(entries.length === 0){
            return {"plaintext": "No DNS results."};
        }
        let rows = [];
        for(let i = 0; i < entries.length; i++){
            let item = entries[i];
            if(!item || typeof item !== "object"){
                continue;
            }
            rows.push({
                "query": {"plaintext": item.query || ""},
                "type": {"plaintext": item.lookup_type || ""},
                "found": {"plaintext": item.found !== undefined ? String(Boolean(item.found)) : ""},
                "host_name": {"plaintext": item.host_name || ""},
                "addresses": {"plaintext": joinList(item.addresses)},
                "aliases": {"plaintext": joinList(item.aliases)},
                "error": {"plaintext": item.error || ""},
            });
        }
        if(rows.length === 0){
            return {"plaintext": combined};
        }
        return {
            "table": [{
                "headers": [
                    {"plaintext": "query", "type": "string"},
                    {"plaintext": "type", "type": "string"},
                    {"plaintext": "found", "type": "string"},
                    {"plaintext": "host_name", "type": "string"},
                    {"plaintext": "addresses", "type": "string", "fillWidth": true},
                    {"plaintext": "aliases", "type": "string"},
                    {"plaintext": "error", "type": "string"},
                ],
                "rows": rows,
                "title": "DNS Lookup Results",
            }]
        };
    }catch(e){
        return {"plaintext": combined};
    }
}
