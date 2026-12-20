function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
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

    let entries = Array.isArray(data.entries) ? data.entries : null;
    if(!entries){
        return {"plaintext": combined};
    }

    let title = data.path ? `Archive: ${data.path}` : "Zip Archive Entries";
    if(data.truncated){
        title += " (truncated)";
    }
    if(entries.length === 0){
        return {"plaintext": data.path ? `Archive "${data.path}" is empty.` : "Archive is empty."};
    }

    let rows = entries.map(function(entry){
        let isDir = Boolean(entry.is_directory);
        let isArchive = Boolean(entry.is_archive);
        let entryType = isDir
            ? "Directory"
            : isArchive
                ? (entry.inspect_error ? `Archive (${entry.inspect_error})` : "Archive")
                : "File";
        return {
            "rowStyle": {},
            "Path": {"plaintext": entry.full_name || entry.name || ""},
            "Type": {"plaintext": entryType},
            "Size": {"plaintext": isDir ? 0 : Number(entry.length || 0)},
            "Compressed": {"plaintext": isDir ? 0 : Number(entry.compressed_length || 0)},
            "Modified": {"plaintext": entry.last_write_time || ""},
        };
    });

    return {
        "table": [{
            "headers": [
                {"plaintext": "Path", "type": "string", "fillWidth": true},
                {"plaintext": "Type", "type": "string", "width": 100},
                {"plaintext": "Size", "type": "size", "width": 120},
                {"plaintext": "Compressed", "type": "size", "width": 120},
                {"plaintext": "Modified", "type": "string", "width": 220},
            ],
            "rows": rows,
            "title": title,
        }]
    };
}
