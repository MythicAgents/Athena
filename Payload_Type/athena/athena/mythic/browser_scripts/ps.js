function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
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
            let proc = data[i];
            rows.push({
                "pid": {"plaintext": String(proc.process_id ?? "")},
                "ppid": {"plaintext": String(proc.parent_process_id ?? "")},
                "name": {"plaintext": proc.name || ""},
                "bin_path": {"plaintext": proc.bin_path || ""},
                "description": {"plaintext": proc.description || ""},
            });
        }
        return {
            "table": [{
                "headers": [
                    {"plaintext": "pid", "type": "number"},
                    {"plaintext": "ppid", "type": "number"},
                    {"plaintext": "name", "type": "string"},
                    {"plaintext": "bin_path", "type": "string", "fillWidth": true},
                    {"plaintext": "description", "type": "string"},
                ],
                "rows": rows,
                "title": "Process List",
            }]
        };
    }catch(e){
        return {"plaintext": combined};
    }
}
