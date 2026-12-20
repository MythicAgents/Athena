function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }

    function formatTimestamp(ms){
        let value = Number(ms);
        if(!value || !Number.isFinite(value) || value <= 0){
            return "";
        }
        let date = new Date(value);
        if(Number.isNaN(date.getTime())){
            return String(ms);
        }
        return date.toISOString().replace("T", " ").replace(/\.\d{3}Z$/, " UTC");
    }

    let combined = responses.join("").trim();
    if(!combined){
        return {"plaintext": "No output from command."};
    }

    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data) && data.error){
            return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
        }
        if(!Array.isArray(data)){
            return {"plaintext": combined};
        }

        let sorted = data.slice().sort(function(a, b){
            return Number(a.process_id ?? 0) - Number(b.process_id ?? 0);
        });

        let rows = [];
        for(let i = 0; i < sorted.length; i++){
            let proc = sorted[i];
            rows.push({
                "pid": {"plaintext": Number(proc.process_id ?? 0)},
                "ppid": {"plaintext": Number(proc.parent_process_id ?? 0)},
                "name": {"plaintext": proc.name || ""},
                "user": {"plaintext": proc.user || ""},
                "architecture": {"plaintext": proc.architecture || ""},
                "start_time": {"plaintext": formatTimestamp(proc.start_time)},
                "bin_path": {"plaintext": proc.bin_path || ""},
                "command_line": {"plaintext": proc.command_line || ""},
                "description": {"plaintext": proc.description || ""},
            });
        }
        return {
            "table": [{
                "headers": [
                    {"plaintext": "pid", "type": "number", "width": 80},
                    {"plaintext": "ppid", "type": "number", "width": 80},
                    {"plaintext": "name", "type": "string"},
                    {"plaintext": "user", "type": "string"},
                    {"plaintext": "architecture", "type": "string", "width": 100},
                    {"plaintext": "start_time", "type": "string", "width": 200},
                    {"plaintext": "bin_path", "type": "string"},
                    {"plaintext": "command_line", "type": "string", "fillWidth": true},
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
