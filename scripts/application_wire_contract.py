# Source-only application surface classifier prototype. No package access.
import hashlib, json, re
class ApplicationContractError(RuntimeError): pass
def require(value, reason):
    if not value: raise ApplicationContractError(reason)
def unique(pairs):
    result={}
    for key,value in pairs:
        require(key not in result,"duplicate application metadata key")
        result[key]=value
    return result
def reject_constant(_):
    raise ApplicationContractError("invalid application metadata scalar")
def canonical_surface(raw, worker="Niobium.Invoicing.Server.dll"):
    require(isinstance(raw,bytes) and 0<len(raw)<=8*1024*1024,"invalid application metadata size")
    try:
        meta=json.loads(raw,object_pairs_hook=unique,parse_constant=reject_constant)
        require(isinstance(meta,list) and 0<len(meta)<=512,"invalid application function inventory")
        functions={}
        for row in meta:
            require(isinstance(row,dict),"invalid application declaration")
            name=row.get("name")
            require(isinstance(name,str) and re.fullmatch(r"[A-Za-z0-9_-]{1,127}",name),"invalid application function name")
            require(name.casefold() not in functions,"ambiguous application function declaration")
            require(row.get("scriptFile")==worker and isinstance(row.get("entryPoint"),str) and len(row["entryPoint"])<=512 and row["entryPoint"],"invalid application function implementation identity")
            bindings=row.get("bindings")
            require(isinstance(bindings,list) and 0<len(bindings)<=32 and all(isinstance(b,dict) and isinstance(b.get("type"),str) for b in bindings),"invalid application function bindings")
            triggers=[b for b in bindings if b["type"].casefold().endswith("trigger")]
            require(len(triggers)==1,"application function requires one known trigger")
            trigger=triggers[0]
            kind=trigger["type"].casefold()
            require(kind in ("httptrigger","servicebustrigger","timertrigger"),"unknown application trigger contract")
            # No hidden weakening: retain the entire original canonical binding
            # and declaration, including authorization, direction and settings.
            if kind=="httptrigger":
                methods=trigger.get("methods")
                require(isinstance(trigger.get("route"),str) and len(trigger["route"])<=512 and trigger["route"],"invalid HTTP route contract")
                require(isinstance(methods,list) and methods and all(isinstance(m,str) and re.fullmatch(r"[A-Za-z]{1,16}",m) for m in methods) and len({m.casefold() for m in methods})==len(methods),"invalid HTTP method contract")
                auth=trigger.get("authLevel")
                require(isinstance(auth,str) and auth.casefold() in ("anonymous","function","admin","system","user"),"unknown HTTP authorization contract")
            elif kind=="servicebustrigger":
                queue=trigger.get("queueName")
                require(isinstance(queue,str) and 0<len(queue)<=512 and not trigger.get("topicName") and not trigger.get("subscriptionName"),"unknown queue contract")
                require("connection" not in trigger or isinstance(trigger["connection"],str),"invalid queue connection contract")
            else:
                require(isinstance(trigger.get("schedule"),str) and 0<len(trigger["schedule"])<=128,"invalid timer contract")
            functions[name.casefold()]=row
        canonical=json.dumps([functions[k] for k in sorted(functions)],sort_keys=True,separators=(",",":"),ensure_ascii=True,allow_nan=False).encode("ascii")
        return hashlib.sha256(canonical).hexdigest()
    except ApplicationContractError:
        raise
    except (ValueError,TypeError,KeyError,AttributeError,RecursionError,UnicodeError):
        raise ApplicationContractError("invalid application metadata") from None

def canonical_contract(function_raw, descriptor_raw):
    surface=canonical_surface(function_raw)
    require(isinstance(descriptor_raw,bytes) and 0<len(descriptor_raw)<=4*1024*1024,"invalid descriptor size")
    def identifier(value):
        return isinstance(value,str) and re.fullmatch(r"[A-Za-z0-9_.:-]{1,200}",value)
    try:
        metadata=json.loads(function_raw,object_pairs_hook=unique,parse_constant=reject_constant)
        trigger_types={row["name"]:next(b["type"].casefold() for b in row["bindings"] if b["type"].casefold().endswith("trigger")) for row in metadata}
        doc=json.loads(descriptor_raw,object_pairs_hook=unique,parse_constant=reject_constant)
        require(isinstance(doc,dict) and set(doc)=={"schema","functions","models"} and type(doc["schema"]) is int and doc["schema"]==1,"unknown application descriptor schema")
        require(isinstance(doc["functions"],list) and 0<len(doc["functions"])<=512 and isinstance(doc["models"],list) and len(doc["models"])<=256,"invalid application descriptor inventory")
        models={}
        for model in doc["models"]:
            require(isinstance(model,dict) and set(model)=={"id","serializer","options","shape"} and identifier(model["id"]) and model["id"] not in models,"invalid or duplicate model descriptor")
            require(model["serializer"] in ("mvc-web","queue-shared","registration","item-response","owned-query","owned-response","operations"),"unknown application serializer contract")
            require(isinstance(model["options"],dict) and model["options"],"serializer settings contract missing")
            require(isinstance(model["shape"],dict) and model["shape"],"unclassified serialized model shape")
            models[model["id"]]=model
        functions={}
        used=set()
        for fn in doc["functions"]:
            require(isinstance(fn,dict) and set(fn)=={"name","classification","semanticsVersion","request","response"},"invalid application capability declaration")
            name=fn["name"]
            require(isinstance(name,str) and name in trigger_types and name not in functions,"application descriptor does not match compiled function")
            require(type(fn["semanticsVersion"]) is int and 0<fn["semanticsVersion"]<=2147483647,"invalid application semantic contract revision")
            for key in ("request","response"):
                refs=fn[key]
                require(isinstance(refs,list) and all(identifier(ref) and ref in models for ref in refs) and len(set(refs))==len(refs),"invalid application model reference")
                used.update(refs)
            kind=fn["classification"]
            trigger=trigger_types[name]
            if trigger=="servicebustrigger":
                require(kind=="queue" and fn["request"] and not fn["response"],"queue payload contract missing")
            elif trigger=="timertrigger":
                require(kind=="timer" and not fn["request"] and not fn["response"],"timer contract mismatch")
            else:
                require(kind in ("application-json","document","oauth","mcp","health","operations-ui","shared-identity","manual-json","status-only"),"unknown HTTP classification")
                if kind=="application-json":
                    require(fn["request"] or fn["response"],"typed application payload contract missing")
            functions[name]=fn
        require(set(functions)==set(trigger_types) and used==set(models),"incomplete compiled application or model coverage")
        canonical={"schema":1,"functionSurfaceSha256":surface,"functions":[functions[k] for k in sorted(functions)],"models":[models[k] for k in sorted(models)]}
        return hashlib.sha256(json.dumps(canonical,sort_keys=True,separators=(",",":"),ensure_ascii=True,allow_nan=False).encode("ascii")).hexdigest()
    except ApplicationContractError:
        raise
    except (ValueError,TypeError,KeyError,AttributeError,StopIteration,RecursionError,UnicodeError):
        raise ApplicationContractError("invalid application descriptor") from None
