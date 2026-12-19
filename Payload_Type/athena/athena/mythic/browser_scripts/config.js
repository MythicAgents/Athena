function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(!data || typeof data !== "object" || Array.isArray(data)){
            return {"plaintext": combined};
        }
        if(data.error){
            return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
        }
        let updatedSet = {};
        if(Array.isArray(data.updated)){
            for(let i = 0; i < data.updated.length; i++){
                updatedSet[data.updated[i]] = true;
            }
        }
        const fields = [
            "sleep",
            "jitter",
            "chunk_size",
            "inject",
            "pretty_output",
            "debug",
            "kill_date",
        ];
        let rows = [];
        for(let i = 0; i < fields.length; i++){
            let key = fields[i];
            let val = data[key];
            rows.push({
                "setting": {"plaintext": key},
                "value": {"plaintext": val !== null && val !== undefined ? String(val) : ""},
                "status": {"plaintext": updatedSet[key] ? "updated" : "unchanged"},
            });
        }
        let tables = [{
            "headers": [
                {"plaintext": "setting", "type": "string"},
                {"plaintext": "value", "type": "string", "fillWidth": true},
                {"plaintext": "status", "type": "string"},
            ],
            "rows": rows,
            "title": "Agent Configuration",
        }];
        if(Array.isArray(data.warnings) && data.warnings.length > 0){
            let warningRows = [];
            for(let i = 0; i < data.warnings.length; i++){
                warningRows.push({
                    "warning": {"plaintext": String(data.warnings[i])},
                });
            }
            tables.push({
                "headers": [
                    {"plaintext": "warning", "type": "string", "fillWidth": true},
                ],
                "rows": warningRows,
                "title": "Warnings",
            });
        }
        return {"table": tables};
    }catch(e){
        return {"plaintext": combined};
    }
}
