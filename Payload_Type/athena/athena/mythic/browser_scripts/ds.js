function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    if(!combined){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }

    let pad2 = function(hex){
        return hex.length < 2 ? "0" + hex : hex;
    };

    let decodeBase64Bytes = function(b64){
        try{
            let binary = atob(b64);
            let bytes = new Uint8Array(binary.length);
            for(let i = 0; i < binary.length; i++){
                bytes[i] = binary.charCodeAt(i);
            }
            return bytes;
        }catch(e){
            return null;
        }
    };

    let decodeBase64Text = function(b64){
        let bytes = decodeBase64Bytes(b64);
        if(!bytes){
            return "(binary data)";
        }
        try{
            if(typeof TextDecoder !== "undefined"){
                return new TextDecoder("utf-8", {fatal: false}).decode(bytes);
            }
            return atob(b64);
        }catch(e){
            return "(binary data)";
        }
    };

    let decodeGuid = function(b64){
        let buf = decodeBase64Bytes(b64);
        if(!buf || buf.length < 16){
            return "(invalid guid)";
        }
        let hex = "";
        for(let i = 0; i < 16; i++){
            hex += pad2(buf[i].toString(16));
        }
        return hex.replace(/(.{2})(.{2})(.{2})(.{2})(.{2})(.{2})(.{2})(.{2})(.{4})(.{12})/, "$4$3$2$1-$6$5-$8$7-$9-$10");
    };

    let decodeSid = function(b64){
        let buf = decodeBase64Bytes(b64);
        if(!buf || buf.length < 8){
            return "(invalid sid)";
        }
        let version = buf[0];
        let subAuthorityCount = buf[1];
        if(buf.length < 8 + subAuthorityCount * 4){
            return "(invalid sid)";
        }
        let idAuthHex = "";
        for(let i = 2; i <= 7; i++){
            idAuthHex += pad2(buf[i].toString(16));
        }
        let identifierAuthority = parseInt(idAuthHex, 16);
        let sid = `S-${version}-${identifierAuthority}`;
        for(let i = 0; i < subAuthorityCount; i++){
            let off = 8 + i * 4;
            let subHex = pad2(buf[off + 3].toString(16))
                + pad2(buf[off + 2].toString(16))
                + pad2(buf[off + 1].toString(16))
                + pad2(buf[off].toString(16));
            sid += `-${parseInt(subHex, 16)}`;
        }
        return sid;
    };

    let decodeFiletime = function(b64){
        let text = decodeBase64Text(b64).trim();
        let ticks = Number(text);
        if(isNaN(ticks)){
            let buf = decodeBase64Bytes(b64);
            if(!buf || buf.length !== 8){
                return "(invalid filetime)";
            }
            let low = (buf[0] | (buf[1] << 8) | (buf[2] << 16) | (buf[3] << 24)) >>> 0;
            let high = (buf[4] | (buf[5] << 8) | (buf[6] << 16) | (buf[7] << 24)) >>> 0;
            ticks = high * 4294967296 + low;
        }
        if(ticks <= 0 || ticks >= 9223372036854775807){
            return "Never";
        }
        let ms = ticks / 10000 - 11644473600000;
        let date = new Date(ms);
        return isNaN(date.getTime()) ? "Never" : date.toISOString();
    };

    let decodeGeneralizedTimes = function(values){
        let out = "";
        for(let i = 0; i < values.length; i++){
            let fullstamp = decodeBase64Text(values[i]);
            let stamp = fullstamp.split(".")[0].replace(/[Zz]$/, "");
            if(stamp.length < 14){
                out += "\n\t\t(binary timestamp data) ";
                continue;
            }
            let year = Number(stamp.substring(0, 4));
            let month = Number(stamp.substring(4, 6)) - 1;
            let day = Number(stamp.substring(6, 8));
            let hour = Number(stamp.substring(8, 10));
            let minute = Number(stamp.substring(10, 12));
            let second = Number(stamp.substring(12, 14));
            let date = new Date(Date.UTC(year, month, day, hour, minute, second));
            out += isNaN(date.getTime()) ? "\n\t\t(binary timestamp data) " : `\n\t\t${date.toISOString()} `;
        }
        return out;
    };

    const filetimeKeys = new Set([
        "pwdlastset",
        "lastlogontimestamp",
        "lastlogon",
        "badpasswordtime",
        "accountexpires",
        "lockouttime",
    ]);
    const generalizedTimeKeys = new Set([
        "whencreated",
        "whenchanged",
        "dscorepropagationdata",
    ]);

    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data)){
            if(data.error){
                return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
            }
            if(data.action){
                let domainPart = data.domain ? ` (${data.domain})` : "";
                let statusPart = data.connected !== undefined ? ` [connected=${Boolean(data.connected)}]` : "";
                let msg = data.message || "";
                return {"plaintext": `[${data.action}]${domainPart}${statusPart}${msg ? ": " + msg : ""}`};
            }
            return {"plaintext": combined};
        }

        if(!Array.isArray(data)){
            return {"plaintext": combined};
        }

        if(data.length === 0){
            return {"plaintext": "No LDAP entries returned."};
        }

        let taskOutput = "";
        for(let i = 0; i < data.length; i++){
            let item = data[i];
            if(!item || typeof item !== "object"){
                continue;
            }
            let dn = item.distinguished_name !== undefined ? item.distinguished_name : (item.DistinguishedName || "(unknown)");
            let attribs = item.attributes !== undefined ? item.attributes : item.Attributes;
            taskOutput += dn + "\n";
            if(attribs && typeof attribs === "object"){
                let keys = Object.keys(attribs);
                for(let k = 0; k < keys.length; k++){
                    let key = keys[k];
                    let keyLower = key.toLowerCase();
                    let attribute = attribs[key];
                    let value = "";
                    if(Array.isArray(attribute) && attribute.length > 0){
                        if(keyLower === "objectguid"){
                            value = decodeGuid(attribute[0]);
                        }else if(keyLower === "objectsid"){
                            value = decodeSid(attribute[0]);
                        }else if(filetimeKeys.has(keyLower)){
                            value = decodeFiletime(attribute[0]);
                        }else if(keyLower === "memberof" || keyLower === "member"){
                            for(let m = 0; m < attribute.length; m++){
                                value += "\n\t\t" + decodeBase64Text(attribute[m]) + " ";
                            }
                        }else if(generalizedTimeKeys.has(keyLower)){
                            value = decodeGeneralizedTimes(attribute);
                        }else{
                            for(let m = 0; m < attribute.length; m++){
                                value += decodeBase64Text(attribute[m]) + " ";
                            }
                        }
                    }
                    taskOutput += `    ${key}: ${value}\n`;
                }
            }
            taskOutput += "\n";
        }
        return {"plaintext": taskOutput};
    }catch(e){
        return {"plaintext": combined};
    }
}
