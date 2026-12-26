import copy, json, unittest
from test_application_release_custody import custody
ApplicationContractError=custody.CustodyError
canonical_surface=custody.canonical_surface
canonical_contract=custody.canonical_contract
def row(name,trigger):
    return {"name":name,"entryPoint":"F."+name,"scriptFile":"Niobium.Invoicing.Server.dll","bindings":[trigger]}
def fixture():
    return [row("Health",{"type":"httpTrigger","name":"request","route":"health","methods":["get"],"authLevel":"Anonymous","direction":"In"}),
            row("OwnedQuery",{"type":"httpTrigger","name":"request","route":"owned/query","methods":["post"],"authLevel":"Anonymous","direction":"In"}),
            row("Receive",{"type":"serviceBusTrigger","name":"message","queueName":"work","connection":"QueueOptions","direction":"In"}),
            row("Cleanup",{"type":"timerTrigger","name":"timer","schedule":"0 * * * * *","direction":"In"})]
def digest(x): return canonical_surface(json.dumps(x).encode())
class Tests(unittest.TestCase):
    def test_stable_reordered(self):
        x=fixture(); self.assertEqual(digest(x),digest(list(reversed(x))))
    def test_missing_current_route_different(self):
        x=fixture(); self.assertNotEqual(digest(x),digest(x[:1]+x[2:]))
    def test_method_auth_queue_timer_change_distinct(self):
        for i,key,value in [(1,"methods",["get"]),(1,"authLevel","Function"),(2,"queueName","other"),(3,"schedule","0 0 * * * *")]:
            a=fixture(); b=copy.deepcopy(a); b[i]["bindings"][0][key]=value
            with self.subTest(key=key): self.assertNotEqual(digest(a),digest(b))
    def test_missing_invalid_unknown(self):
        for edit in ("duplicate","ambiguous","unknown","bad_route","bad_auth","no_binding","bad_json","nan"):
            x=fixture()
            if edit=="duplicate": x.append(copy.deepcopy(x[0]))
            elif edit=="ambiguous": x[0]["bindings"].append(copy.deepcopy(x[0]["bindings"][0]))
            elif edit=="unknown": x[0]["bindings"][0]["type"]="otherTrigger"
            elif edit=="bad_route": x[0]["bindings"][0]["route"]=""
            elif edit=="bad_auth": x[0]["bindings"][0]["authLevel"]="unknown"
            elif edit=="no_binding": x[0]["bindings"]=[]
            elif edit=="nan": x[0]["unexpected"]=float("nan")
            raw=b'[{"name":"x","name":"y"}]' if edit=="bad_json" else json.dumps(x).encode()
            with self.subTest(edit=edit),self.assertRaises(ApplicationContractError): canonical_surface(raw)
    def test_unknown_queue_topic_rejected(self):
        x=fixture(); x[2]["bindings"][0]["topicName"]="topic"
        with self.assertRaises(ApplicationContractError): digest(x)


def desc():
    def param(name,type_name,binding,alias=None):
        return {"name":name,"type":type_name,"binding":binding,"alias":alias,"nullable":"NotNull","hasDefault":False}
    def fn(n,c,q=[],r=[]):
        binding=("servicebus-envelope" if c=="queue" else "timer-trigger" if c=="timer" else "http-request")
        trigger_name=("message" if c=="queue" else "timer" if c=="timer" else "request")
        params=[param(trigger_name,"Synthetic.Trigger",binding)]
        if n=="OwnedQuery":params.append(param("query","Synthetic.Query","from-body"))
        return {"name":n,"classification":c,"authority":"synthetic","semanticsVersion":1,"manualContract":"fictional behavior","parameterBindings":params,"request":q,"response":r}
    return {"schema":1,"functions":[fn("Health","health"),fn("OwnedQuery","application-json",["mvc-web:Synthetic.Query"],["mvc-web:Synthetic.Result"]),fn("Receive","queue",["queue-shared:Synthetic.Work"]),fn("Cleanup","timer")],"models":[{"id":"mvc-web:Synthetic.Query","serializer":"mvc-web","options":{"caseInsensitive":True},"shape":{"type":"object","properties":{"limit":{"type":"integer"}}}},{"id":"mvc-web:Synthetic.Result","serializer":"mvc-web","options":{"caseInsensitive":True},"shape":{"type":"array"}},{"id":"queue-shared:Synthetic.Work","serializer":"queue-shared","options":{"caseInsensitive":True},"shape":{"type":"object","required":["id"]}},
            {"id":"queue-published:Fictional","serializer":"queue-published","options":{"caseInsensitive":True},"shape":{"type":"object"}}],
            "outbound":[{"name":"FictionalNotification","authority":"synthetic","semanticsVersion":1,"model":"queue-published:Fictional","queue":"fictional","contentType":"application/json","messageType":"Fictional, Synthetic","identityMapping":"fictional ID","destinationPolicy":"fictional destination","channel":"fictional","envelope":{"body":"fictional JSON"},"representativeSha256":"a"*64}],"dependencies":[{"name":"Synthetic.Shared","version":"1.0","informationalVersion":"1.0"}]}
def contract(m,d,host=None):
    if host is None:host={"version":"2.0","extensions":{"http":{"routePrefix":""},"serviceBus":{"autoCompleteMessages":True}}}
    return canonical_contract(json.dumps(m).encode(),json.dumps(d).encode(),json.dumps(host).encode())
class DescriptorTests(unittest.TestCase):
    def test_stable_order(self):
        a=desc();b=copy.deepcopy(a);b["functions"].reverse();b["models"].reverse()
        self.assertEqual(contract(fixture(),a),contract(list(reversed(fixture())),b))
    def test_model_and_semantic_changes_change_digest(self):
        a=desc()
        for edit in ("shape","revision","serializer","options","authority","manual","parameter","outbound","dependency"):
            b=copy.deepcopy(a)
            if edit=="shape": b["models"][0]["shape"]["properties"]["limit"]["type"]="string"
            elif edit=="revision": b["functions"][1]["semanticsVersion"]=2
            elif edit=="serializer":b["models"][1]["serializer"]="owned-response";b["models"][1]["id"]="owned-response:Synthetic.Result";b["functions"][1]["response"]=["owned-response:Synthetic.Result"]
            elif edit=="options":b["models"][0]["options"]["caseInsensitive"]=False
            elif edit=="authority":b["functions"][1]["authority"]="another-authority"
            elif edit=="manual":b["functions"][1]["manualContract"]="changed fictional binding"
            elif edit=="parameter":b["functions"][1]["parameterBindings"].append({"name":"cursor","type":"System.String","binding":"from-query","alias":"cursor","nullable":"Nullable","hasDefault":False})
            elif edit=="outbound":b["outbound"][0]["queue"]="another-fictional"
            else:b["dependencies"][0]["version"]="2.0"
            with self.subTest(edit=edit):self.assertNotEqual(contract(fixture(),a),contract(fixture(),b))
    def test_packaged_host_settlement_configuration_changes_digest(self):
        first={"version":"2.0","extensions":{"http":{"routePrefix":""},"serviceBus":{"autoCompleteMessages":True}}}
        second=copy.deepcopy(first)
        second["extensions"]["serviceBus"]["autoCompleteMessages"]=False
        self.assertNotEqual(contract(fixture(),desc(),first),contract(fixture(),desc(),second))
        second["extensions"]["http"]["routePrefix"]="api"
        with self.assertRaises(ApplicationContractError):contract(fixture(),desc(),second)

    def test_compiled_inventory_and_models_fail_closed(self):
        for edit in ("missingFunction","newFunction","duplicateModel","badRef","missingQueue","unknownSchema","unclassified","unused","boolRevision","unknownSerializer","missingOptions","missingAuthority","unclassifiedBinding","missingOutbound","missingDependency","missingTriggerName","missingBinding","triggerMismatch","bodyMismatch","routeMismatch","wrongModelId","wrongQueueSerializer"):
            m=fixture(); d=desc()
            if edit=="missingFunction": d["functions"].pop()
            elif edit=="newFunction": m.append(row("New",{"type":"httpTrigger","name":"request","route":"new","methods":["post"],"authLevel":"Function"}))
            elif edit=="duplicateModel": d["models"].append(copy.deepcopy(d["models"][0]))
            elif edit=="badRef":d["functions"][1]["request"]=["Unknown"]
            elif edit=="missingQueue":d["functions"][2]["request"]=[]
            elif edit=="unknownSchema":d["schema"]=2
            elif edit=="unclassified":d["functions"][1]["classification"]="unknown"
            elif edit=="unused":d["models"].append({"id":"mvc-web:Synthetic.Orphan","serializer":"mvc-web","options":{"caseInsensitive":True},"shape":{"type":"null"}})
            elif edit=="boolRevision":d["functions"][0]["semanticsVersion"]=True
            elif edit=="unknownSerializer":d["models"][0]["serializer"]="unknown"
            elif edit=="missingOptions":d["models"][0]["options"]={}
            elif edit=="missingAuthority":d["functions"][1]["authority"]=""
            elif edit=="unclassifiedBinding":d["functions"][1]["parameterBindings"]=[{"name":"x","type":"System.String","binding":"unknown","alias":None,"nullable":"Unknown","hasDefault":False}]
            elif edit=="missingOutbound":d["outbound"]=[]
            elif edit=="missingDependency":d["dependencies"]=[]
            elif edit=="missingTriggerName":del m[0]["bindings"][0]["name"]
            elif edit=="missingBinding":d["functions"][0]["parameterBindings"]=[]
            elif edit=="triggerMismatch":d["functions"][0]["parameterBindings"][0]["name"]="other"
            elif edit=="bodyMismatch":d["functions"][1]["parameterBindings"][1]["type"]="Synthetic.Other"
            elif edit=="routeMismatch":m[1]["bindings"][0]["route"]="owned/{unbound}"
            elif edit=="wrongModelId":d["models"][0]["id"]="wrong:Synthetic.Query";d["functions"][1]["request"]=["wrong:Synthetic.Query"]
            elif edit=="wrongQueueSerializer":d["models"][2]["id"]="mvc-web:Synthetic.Work";d["models"][2]["serializer"]="mvc-web";d["functions"][2]["request"]=["mvc-web:Synthetic.Work"]
            with self.subTest(edit=edit),self.assertRaises(ApplicationContractError):contract(m,d)
if __name__=="__main__":unittest.main(verbosity=2)
