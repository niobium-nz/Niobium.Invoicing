"""Inspect only the two wholly fictional TRX methods from this disposable run.

No historical artifacts, credentials, public IDs, raw XML/text or file paths
are output. This is grammar qualification, not trusted deployment evidence.
"""
import importlib.util
import json
from pathlib import Path
import sys
from types import MappingProxyType

ROOT_TAGS=("Times","TestSettings","Results","TestDefinitions","TestEntries","TestLists","ResultSummary")
DEF_TAGS=("Execution","TestMethod","Owners","Description","TestCategory","Properties")
ROW_TAGS=("Output","ResultFiles","ErrorInfo","InnerResults")
SUMMARY_TAGS=("Counters","Output","RunInfos","ResultFiles")
TOY={("FictionalToy.ToyTests","First"):"toy-first",("FictionalToy.ToyTests","Second"):"toy-second"}


def emit(record):
    print(json.dumps(record,sort_keys=True,separators=(",",":")))


def shape(elements, allowed, namespace):
    nodes=[node.tag for node in elements]
    return {label:nodes.count(namespace+label) for label in allowed}|{
        "unknown":sum(node not in {namespace+label for label in allowed} for node in nodes)}


def main():
    if len(sys.argv)!=2:
        emit({"category":"invalid toy invocation"}); return 1
    folder=Path(sys.argv[1])
    files=list(folder.glob("*.trx"))
    if len(files)!=1 or not files[0].is_file() or files[0].is_symlink() or files[0].stat().st_size>8*1024*1024:
        emit({"category":"missing or invalid single fictional result"});return 1
    path=Path(__file__).resolve().parents[2]/"scripts/summarize_deployed_acceptance.py"
    spec=importlib.util.spec_from_file_location("fictional_candidate_parser",path)
    parser=importlib.util.module_from_spec(spec)
    sys.modules[spec.name]=parser
    spec.loader.exec_module(parser)
    raw=files[0].read_bytes()
    try:
        root=parser.parse_document(raw)
    except parser.ReceiptError:
        emit({"category":"fictional document syntax rejected"});return 1
    namespace=parser.NS
    defs=root.findall(namespace+"TestDefinitions")
    rows=root.findall(namespace+"Results")
    summaries=root.findall(namespace+"ResultSummary")
    ds=list(defs[0]) if len(defs)==1 else []
    rs=list(rows[0]) if len(rows)==1 else []
    ss=list(summaries[0]) if len(summaries)==1 else []
    ctr=[x for x in ss if x.tag==namespace+"Counters"]
    counters=ctr[0].attrib if len(ctr)==1 else {}
    known=tuple(sorted({"total","executed","passed"}|parser.COUNTERS))
    numbers={key:int(value) for key,value in counters.items() if key in known and
             isinstance(value,str) and value.isascii() and value.isdigit() and len(value)<=6}
    methods=[]
    for node in ds:
        method=node.findall(namespace+"TestMethod")
        if len(method)==1:
            methods.append((method[0].get("className"),method[0].get("name")))
    emit({"rootShape":shape(root,ROOT_TAGS,namespace),
          "definitionCount":len(ds),"definitionChildShape":shape([x for n in ds for x in n],DEF_TAGS,namespace),
          "resultCount":len(rs),"resultChildShape":shape([x for n in rs for x in n],ROW_TAGS,namespace),
          "summaryShape":shape(ss,SUMMARY_TAGS,namespace),
          "fixedCounters":numbers,"unknownCounterFields":sum(key not in known for key in counters),
          "exactFictionalMethods":len(methods)==2 and set(methods)==set(TOY),
          "bothPassed":len(rs)==2 and all(x.get("outcome")=="Passed" for x in rs)})
    if not(len(methods)==2 and set(methods)==set(TOY) and len(rs)==2 and
           all(x.get("outcome")=="Passed" for x in rs)):
        emit({"category":"unexpected fictional roster"});return 1
    # The production module itself is unchanged; substitute only the fixed
    # fictional method roster in this one process, with fabricated coordinates.
    parser.METHODS=MappingProxyType(TOY)
    expected=parser.Coordinates("a"*40,"a"*40,"b"*40,1,1,"candidate",2)
    try:
        result=parser.summarize(raw,expected,expected)
    except parser.ReceiptError as exc:
        categories={
            "unexpected result document structure":"document_structure",
            "unexpected result counter fields":"counter_fields",
            "unexpected result invocation structure":"invocation_structure",
            "incomplete or unsuccessful result summary":"counter_values",
            "invalid test definition":"definition",
            "invalid result identifier":"identifier",
            "required test missing or duplicated":"required_roster",
            "missing, duplicate or mismatched test result":"correspondence",
            "unsuccessful result summary":"summary",
        }
        emit({"category":categories.get(str(exc),"other_fixed_parser_refusal"),"parserAccepted":False})
        return 1
    accepted=result.get("total")==result.get("passed")==2 and result.get("required")=={"toy-first":1,"toy-second":1}
    emit({"category":"fictional_parser_acceptance" if accepted else "fictional_parser_receipt_mismatch",
          "parserAccepted":accepted,"total":2 if accepted else 0,"passed":2 if accepted else 0})
    return 0 if accepted else 1


if __name__=="__main__":
    try:
        sys.exit(main())
    except Exception:
        emit({"category":"fictional proof unavailable"});sys.exit(1)
