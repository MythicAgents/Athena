function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No findings matched." : "Waiting for response..."};
    }

    const combined = responses.join("\n").trim();
    if(!combined){
        return {"plaintext": task.completed ? "No findings matched." : "Waiting for response..."};
    }

    const severityRank = {
        "Black": 4,
        "Red": 3,
        "Yellow": 2,
        "Green": 1,
        "Gray": 0,
    };

    const rowBg = {
        "Black": "rgba(180, 35, 24, 0.25)",
        "Red": "rgba(217, 45, 32, 0.16)",
        "Yellow": "rgba(220, 104, 3, 0.14)",
        "Green": "rgba(18, 183, 106, 0.10)",
        "Gray": "rgba(152, 162, 179, 0.10)",
    };

    const lines = combined.split(/\r?\n/).map(l => l.trim()).filter(l => l.length > 0);
    const findings = [];
    const errors = [];

    for(let i = 0; i < lines.length; i++){
        try{
            const item = JSON.parse(lines[i]);
            if(!item || typeof item !== "object" || Array.isArray(item)){
                errors.push(lines[i]);
                continue;
            }
            if(item.path === undefined && item.error){
                errors.push(item.code ? `[${item.code}] ${item.error}` : String(item.error));
                continue;
            }
            findings.push(item);
        }catch(e){
            errors.push(lines[i]);
        }
    }

    if(findings.length === 0){
        if(errors.length > 0){
            return {"plaintext": errors.join("\n")};
        }
        return {"plaintext": task.completed ? "No findings matched." : "Waiting for response..."};
    }

    findings.sort(function(a, b){
        const rankDiff = (severityRank[b.triage] ?? -1) - (severityRank[a.triage] ?? -1);
        if(rankDiff !== 0){
            return rankDiff;
        }
        return String(a.path || "").localeCompare(String(b.path || ""));
    });

    const rows = findings.map(function(item){
        const displayPath = item.alternative_path
            ? `${item.path} (as ${item.alternative_path})`
            : String(item.path || "");
        const bg = rowBg[item.triage];
        return {
            "rowStyle": bg ? {"backgroundColor": bg} : {},
            "triage": {"plaintext": item.triage || ""},
            "kind": {"plaintext": item.kind || ""},
            "rule": {"plaintext": item.rule || ""},
            "access": {"plaintext": item.access || ""},
            "path": {"plaintext": displayPath},
            "size": {"plaintext": Number(item.size_bytes || 0)},
            "modified": {"plaintext": item.last_write_utc || ""},
            "matched": {"plaintext": item.matched || ""},
            "context": {"plaintext": item.context || ""},
        };
    });

    const tables = [{
        "headers": [
            {"plaintext": "triage", "type": "string", "width": 80},
            {"plaintext": "kind", "type": "string", "width": 90},
            {"plaintext": "rule", "type": "string"},
            {"plaintext": "access", "type": "string", "width": 70},
            {"plaintext": "path", "type": "string"},
            {"plaintext": "size", "type": "size", "width": 100},
            {"plaintext": "modified", "type": "string", "width": 170},
            {"plaintext": "matched", "type": "string"},
            {"plaintext": "context", "type": "string", "fillWidth": true},
        ],
        "rows": rows,
        "title": "Folder Triage Findings",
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
