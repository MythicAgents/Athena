function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let rows = [];
    let errors = [];
    for(let i = 0; i < responses.length; i++){
        let raw = responses[i];
        if(!raw || !raw.trim()){
            continue;
        }
        try{
            let data = JSON.parse(raw.trim());
            if(data && typeof data === "object" && !Array.isArray(data)){
                if(data.error && data.loaded === undefined){
                    errors.push(data.code ? `[${data.code}] ${data.error}` : data.error);
                    continue;
                }
                if(data.loaded !== undefined){
                    rows.push({
                        "file_id": {"plaintext": data.file_id || ""},
                        "loaded": {"plaintext": String(Boolean(data.loaded))},
                        "bytes": {"plaintext": String(data.bytes ?? "")},
                        "error": {"plaintext": data.error || ""},
                    });
                    continue;
                }
            }
            errors.push(raw);
        }catch(e){
            errors.push(raw);
        }
    }
    if(rows.length > 0){
        return {
            "table": [{
                "headers": [
                    {"plaintext": "file_id", "type": "string"},
                    {"plaintext": "loaded", "type": "string"},
                    {"plaintext": "bytes", "type": "number"},
                    {"plaintext": "error", "type": "string", "fillWidth": true},
                ],
                "rows": rows,
                "title": "Python Library Load",
            }]
        };
    }
    return {"plaintext": errors.length > 0 ? errors.join("\n") : responses.join("\n")};
}
