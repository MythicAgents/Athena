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

    function makeRow(entry){
        let isFile = Boolean(entry.is_file);
        return {
            "rowStyle": {},
            "Name": {"plaintext": entry.name || ""},
            "Type": {"plaintext": isFile ? "File" : "Directory"},
            "Size": {"plaintext": isFile ? Number(entry.size || 0) : 0},
            "Modified": {"plaintext": formatTimestamp(entry.modify_time)},
            "Accessed": {"plaintext": formatTimestamp(entry.access_time)},
        };
    }

    let combined = responses.join("").trim();
    if(!combined){
        return {"plaintext": "No output from command."};
    }

    let data;
    try{
        data = JSON.parse(combined);
    }catch(e){
        return {"plaintext": combined};
    }

    if(!data || typeof data !== "object" || Array.isArray(data)){
        return {"plaintext": combined};
    }

    if(data.error){
        return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
    }

    if(task.status && task.status.includes("error")){
        return {"plaintext": combined};
    }

    let headers = [
        {"plaintext": "Name", "type": "string", "fillWidth": true},
        {"plaintext": "Type", "type": "string", "width": 100},
        {"plaintext": "Size", "type": "size", "width": 120},
        {"plaintext": "Modified", "type": "string", "width": 200},
        {"plaintext": "Accessed", "type": "string", "width": 200},
    ];

    let location = data.path || (data.parent_path ? `${data.parent_path}/${data.name || ""}` : (data.name || ""));
    let title = data.host && location
        ? `${data.host} - ${location}`
        : (location || "Directory Listing");

    if(data.is_file){
        return {
            "table": [{
                "headers": headers,
                "rows": [makeRow(data)],
                "title": title,
            }]
        };
    }

    let files = Array.isArray(data.files) ? data.files.slice() : [];
    if(files.length === 0){
        return {"plaintext": location ? `Directory "${location}" is empty.` : "Directory is empty."};
    }

    files.sort(function(a, b){
        let aIsFile = Boolean(a.is_file);
        let bIsFile = Boolean(b.is_file);
        if(aIsFile !== bIsFile){
            return aIsFile ? 1 : -1;
        }
        return String(a.name || "").localeCompare(String(b.name || ""), undefined, {sensitivity: "base"});
    });

    let rows = files.map(makeRow);
    return {
        "table": [{
            "headers": headers,
            "rows": rows,
            "title": title,
        }]
    };
}
