function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let formatBytes = function(bytes){
        if(bytes === null || bytes === undefined || isNaN(bytes) || bytes < 0){
            return "";
        }
        if(bytes === 0){
            return "0 B";
        }
        const units = ["B", "KB", "MB", "GB", "TB", "PB"];
        let idx = 0;
        let value = Number(bytes);
        while(value >= 1024 && idx < units.length - 1){
            value /= 1024;
            idx++;
        }
        return idx === 0 ? `${value} ${units[idx]}` : `${value.toFixed(2)} ${units[idx]}`;
    };
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data) && data.error){
            return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
        }
        if(!Array.isArray(data)){
            return {"plaintext": combined};
        }
        let rows = [];
        for(let i = 0; i < data.length; i++){
            let d = data[i];
            let ready = Boolean(d.is_ready);
            rows.push({
                "name": {"plaintext": d.name || ""},
                "type": {"plaintext": d.type || ""},
                "label": {"plaintext": d.label || ""},
                "format": {"plaintext": d.format || ""},
                "free": {"plaintext": ready ? formatBytes(d.free_bytes) : "-"},
                "total": {"plaintext": ready ? formatBytes(d.total_bytes) : "-"},
                "ready": {"plaintext": String(ready)},
            });
        }
        return {
            "table": [{
                "headers": [
                    {"plaintext": "name", "type": "string"},
                    {"plaintext": "type", "type": "string"},
                    {"plaintext": "label", "type": "string"},
                    {"plaintext": "format", "type": "string"},
                    {"plaintext": "free", "type": "string"},
                    {"plaintext": "total", "type": "string"},
                    {"plaintext": "ready", "type": "string"},
                ],
                "rows": rows,
                "title": "Drives",
            }]
        };
    }catch(e){
        return {"plaintext": combined};
    }
}
