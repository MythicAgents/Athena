function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("\n").trim();
    if(!combined){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let formatShareType = function(typeVal){
        if(typeVal === null || typeVal === undefined){
            return "";
        }
        const n = Number(typeVal) >>> 0;
        const special = (n & 0x80000000) !== 0;
        const base = n & 0x0FFFFFFF;
        let label = "Unknown";
        if(base === 0){ label = "Disk"; }
        else if(base === 1){ label = "Print"; }
        else if(base === 2){ label = "Device"; }
        else if(base === 3){ label = "IPC"; }
        return special ? `${label} (Special, ${n})` : `${label} (${n})`;
    };
    let lines = combined.split(/\r?\n/).map(l => l.trim()).filter(l => l.length > 0);
    let rows = [];
    let errors = [];
    for(let i = 0; i < lines.length; i++){
        try{
            let item = JSON.parse(lines[i]);
            if(!item || typeof item !== "object" || Array.isArray(item)){
                errors.push(lines[i]);
                continue;
            }
            if(item.host === undefined && item.error){
                errors.push(item.code ? `[${item.code}] ${item.error}` : String(item.error));
                continue;
            }
            let host = item.host || "";
            if(item.error){
                rows.push({
                    "host": {"plaintext": host},
                    "name": {"plaintext": "-"},
                    "type": {"plaintext": "-"},
                    "remark": {"plaintext": "-"},
                    "error": {"plaintext": String(item.error)},
                });
                continue;
            }
            let shares = Array.isArray(item.shares) ? item.shares : [];
            if(shares.length === 0){
                rows.push({
                    "host": {"plaintext": host},
                    "name": {"plaintext": "(no shares)"},
                    "type": {"plaintext": "-"},
                    "remark": {"plaintext": ""},
                    "error": {"plaintext": ""},
                });
                continue;
            }
            for(let j = 0; j < shares.length; j++){
                let s = shares[j] || {};
                rows.push({
                    "host": {"plaintext": host},
                    "name": {"plaintext": s.name || ""},
                    "type": {"plaintext": formatShareType(s.type)},
                    "remark": {"plaintext": s.remark || ""},
                    "error": {"plaintext": ""},
                });
            }
        }catch(e){
            errors.push(lines[i]);
        }
    }
    if(rows.length === 0){
        return {"plaintext": errors.length > 0 ? errors.join("\n") : combined};
    }
    let tables = [{
        "headers": [
            {"plaintext": "host", "type": "string"},
            {"plaintext": "name", "type": "string"},
            {"plaintext": "type", "type": "string"},
            {"plaintext": "remark", "type": "string", "fillWidth": true},
            {"plaintext": "error", "type": "string"},
        ],
        "rows": rows,
        "title": "Shares",
    }];
    if(errors.length > 0){
        tables.push({
            "headers": [
                {"plaintext": "error", "type": "string", "fillWidth": true},
            ],
            "rows": errors.map(function(err){
                return {"error": {"plaintext": String(err)}};
            }),
            "title": "Errors",
        });
    }
    return {"table": tables};
}
