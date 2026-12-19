function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data)){
            if(data.error && data.pid === undefined){
                return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
            }
            if(Array.isArray(data.results)){
                if(data.results.length === 0){
                    return {"plaintext": `No processes found matching '${data.name || ""}'.`};
                }
                let rows = [];
                for(let i = 0; i < data.results.length; i++){
                    let r = data.results[i];
                    rows.push({
                        "pid": {"plaintext": String(r.pid ?? "")},
                        "killed": {"plaintext": String(Boolean(r.killed))},
                        "error": {"plaintext": r.error || ""},
                    });
                }
                return {
                    "table": [{
                        "headers": [
                            {"plaintext": "pid", "type": "number"},
                            {"plaintext": "killed", "type": "string"},
                            {"plaintext": "error", "type": "string", "fillWidth": true},
                        ],
                        "rows": rows,
                        "title": `Kill '${data.name || ""}' (${data.killed ?? 0}/${data.matched ?? rows.length} killed)`,
                    }]
                };
            }
            if(data.pid !== undefined){
                if(data.killed){
                    let treeNote = data.tree ? " (process tree)" : "";
                    return {"plaintext": `Process ID ${data.pid} killed${treeNote}.`};
                }
                return {"plaintext": `Failed to kill process ID ${data.pid}${data.error ? ": " + data.error : "."}`};
            }
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
