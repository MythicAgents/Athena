function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let joinList = function(list){
        return Array.isArray(list) ? list.join(", ") : "";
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
            let iface = data[i];
            rows.push({
                "name": {"plaintext": iface.name || ""},
                "status": {"plaintext": iface.status || ""},
                "type": {"plaintext": iface.type || ""},
                "mac_address": {"plaintext": iface.mac_address || ""},
                "ipv4": {"plaintext": joinList(iface.ipv4_addresses)},
                "subnet_masks": {"plaintext": joinList(iface.subnet_masks)},
                "ipv6": {"plaintext": joinList(iface.ipv6_addresses)},
                "gateways": {"plaintext": joinList(iface.gateways)},
                "dns_servers": {"plaintext": joinList(iface.dns_servers)},
                "description": {"plaintext": iface.description || ""},
            });
        }
        return {
            "table": [{
                "headers": [
                    {"plaintext": "name", "type": "string"},
                    {"plaintext": "status", "type": "string"},
                    {"plaintext": "type", "type": "string"},
                    {"plaintext": "mac_address", "type": "string"},
                    {"plaintext": "ipv4", "type": "string"},
                    {"plaintext": "subnet_masks", "type": "string"},
                    {"plaintext": "ipv6", "type": "string"},
                    {"plaintext": "gateways", "type": "string"},
                    {"plaintext": "dns_servers", "type": "string"},
                    {"plaintext": "description", "type": "string", "fillWidth": true},
                ],
                "rows": rows,
                "title": "Network Interfaces",
            }]
        };
    }catch(e){
        return {"plaintext": combined};
    }
}
