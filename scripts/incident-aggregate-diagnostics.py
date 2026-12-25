"""Sanitized same-tier aggregate incident diagnostics; never reads invoice rows or messages."""
from datetime import datetime,timedelta,timezone
import json
import math
import os
import subprocess
from urllib.parse import urlencode
from uuid import UUID

import deployment_identity as delivery

BIN=timedelta(minutes=5)
INGESTION_GRACE=timedelta(minutes=10)
AGE_THRESHOLD_SECONDS=60
FAILED_ATTEMPT_THRESHOLD=3
QUEUE="issueinvoicecommand"


class Unverified(Exception):
    pass


def require(condition,label):
    if not condition: raise Unverified(label)


def azure(*args):
    try:
        r=subprocess.run(["az",*args,"--only-show-errors","--output","json"],capture_output=True,timeout=75)
        if r.returncode:
            denied=any(code in r.stderr for code in (b"AuthorizationFailed",b"AuthorizationPermissionMismatch",b"Forbidden"))
            raise Unverified("Azure read permission denied" if denied else "Azure read unavailable")
        return json.loads(r.stdout)
    except (OSError,subprocess.TimeoutExpired,ValueError):
        raise Unverified("Azure read unavailable") from None


def iso(value):
    return value.astimezone(timezone.utc).isoformat().replace("+00:00","Z")


def parse_time(value):
    parsed=datetime.fromisoformat(value.replace("Z","+00:00"))
    require(parsed.tzinfo is not None,"invalid telemetry time")
    return parsed.astimezone(timezone.utc)


def window(now,minutes):
    require(minutes in (30,60),"choose a bounded diagnostic window")
    end=(now-INGESTION_GRACE).replace(second=0,microsecond=0)
    end-=timedelta(minutes=end.minute%5)
    return end-timedelta(minutes=minutes),end


def finite(value):
    return type(value) in (int,float) and math.isfinite(value) and value>=0


def count(value):
    return finite(value) and int(value)==value


def metric_query(stage,start,end):
    role=f"Niobium.Invoicing.Server.{stage.title()}"
    # Aggregates only. valueMax is preferred; a multi-sample average is
    # never mislabeled as the maximum observed queue wait.
    return f"""customMetrics
| where timestamp >= datetime({iso(start)}) and timestamp < datetime({iso(end)})
| where cloud_RoleName == "{role}"
| where name in ("niobium.invoicing.queue.age", "niobium.invoicing.queue.processed", "niobium.invoicing.queue.processing.duration")
| extend samples=tolong(coalesce(valueCount,1)), total=todouble(coalesce(valueSum,value)), outcome=tostring(customDimensions.outcome)
| extend observedMax=coalesce(valueMax,iff(samples==1,todouble(value),real(null)))
| where samples>0 and total>=0
| summarize ageSamples=sumif(samples,name=="niobium.invoicing.queue.age" and isnotnull(observedMax)),
    ageMax=maxif(observedMax,name=="niobium.invoicing.queue.age"),
    processed=sumif(total,name=="niobium.invoicing.queue.processed"),
    failed=sumif(total,name=="niobium.invoicing.queue.processed" and outcome=="failed"),
    cancelled=sumif(total,name=="niobium.invoicing.queue.processed" and outcome=="cancelled")
    by bin(timestamp,5m)
| project timestamp,ageSamples,ageMax,processed,failed,cancelled
| order by timestamp asc"""


def parse_bins(rows,start,end):
    require(isinstance(rows,list) and len(rows)<=int((end-start)/BIN),"unexpected telemetry aggregate cardinality")
    result={}
    for row in rows:
        require(isinstance(row,list) and len(row)==6,"unexpected telemetry aggregate shape")
        ts=parse_time(row[0])
        require(start<=ts<end and (ts-start)%BIN==timedelta(0) and ts not in result,"invalid or duplicate metric bin")
        age,mx,processed,failed,cancelled=row[1:]
        require(count(age) and (mx is None or finite(mx)) and (age>0)==(mx is not None) and
                all(count(v) for v in (processed,failed,cancelled)) and failed+cancelled<=processed,"invalid metric aggregate")
        result[ts]={"ageSamples":int(age),"ageMax":mx,"processed":int(processed),"failed":int(failed),"cancelled":int(cancelled)}
    return result


def consecutive(bins,start,end,predicate):
    run=0
    while start<end:
        value=bins.get(start)
        run=run+1 if value is not None and predicate(value) else 0
        if run>=3: return True
        start+=BIN
    return False


def classify(queue,bins,start,end,health):
    signals=[]
    if not health: signals.append("deployment_health_unverified")
    if queue is not None:
        if queue["dead"]>0: signals.append("dead_letter_backlog")
        if queue["active"]>0 and not any(b["processed"]>0 for b in bins.values()):
            signals.append("active_backlog_without_observed_processing")
    if consecutive(bins,start,end,lambda b:b["ageSamples"]>0 and b["ageMax"]>=AGE_THRESHOLD_SECONDS):
        signals.append("sustained_observed_processing_age")
    if consecutive(bins,start,end,lambda b:b["failed"]>=FAILED_ATTEMPT_THRESHOLD):
        signals.append("sustained_failed_processing_attempts")
    if not bins: signals.append("queue_telemetry_not_observed")
    if len(bins)<int((end-start)/BIN): signals.append("incomplete_metric_bin_coverage")
    return signals or ["no_configured_signal_observed"]


def selected_tier(env):
    stage=env.get("DIAGNOSTIC_ENVIRONMENT")
    require(stage in delivery.HOSTS,"select TEST or PROD")
    sub,tenant=UUID(env["DIAGNOSTIC_SUBSCRIPTION_ID"]),UUID(env["DIAGNOSTIC_TENANT_ID"])
    current=azure("account","show","--query","{id:id,tenant:tenantId}")
    require(sub.int and tenant.int and UUID(current["id"])==sub and UUID(current["tenant"])==tenant,"wrong selected Azure account")
    return stage,str(sub)


def queue_snapshot(stage,subscription):
    group=f"rg-niobium-invoicing-{stage}"
    namespace=f"niobiuminvoicing-sb-{stage}"
    value=azure("servicebus","queue","show","--resource-group",group,"--namespace-name",namespace,"--name",QUEUE,
                "--query","{id:id,active:countDetails.activeMessageCount,dead:countDetails.deadLetterMessageCount,scheduled:countDetails.scheduledMessageCount,status:status}")
    expected=f"/subscriptions/{subscription}/resourceGroups/{group}/providers/Microsoft.ServiceBus/namespaces/{namespace}/queues/{QUEUE}"
    require(value["id"].lower()==expected.lower() and all(count(value[k]) for k in ("active","dead","scheduled")) and
            value["status"] in ("Active","Disabled","SendDisabled","ReceiveDisabled","Creating","Deleting","Renaming","Unknown"),
            "invalid same-tier broker snapshot")
    return {k:value[k] for k in ("active","dead","scheduled","status")}


def processing_bins(stage,subscription,start,end):
    group=f"rg-niobium-invoicing-{stage}"
    component=f"niobiuminvoicing-appi-{stage}"
    selected=azure("resource","show","--resource-group",group,"--name",component,
                   "--resource-type","Microsoft.Insights/components","--api-version","2020-02-02","--query","{id:id,app:properties.AppId}")
    expected=f"/subscriptions/{subscription}/resourceGroups/{group}/providers/Microsoft.Insights/components/{component}"
    require(selected["id"].lower()==expected.lower() and UUID(selected["app"]).int,"invalid same-tier telemetry component")
    # The reviewed infra binds this component to this tier. This aggregate
    # diagnostic does not pull the Function app's full connection-string
    # settings to assert exporter equality; missing/wrong-route telemetry
    # remains unverified. The deployed TEST suite verifies the actual destination.
    url=f"https://api.applicationinsights.io/v1/apps/{UUID(selected['app'])}/query?"+urlencode({"query":metric_query(stage,start,end)})
    rows=azure("rest","--method","get","--resource","https://api.applicationinsights.io","--url",url,"--query","tables[0].rows")
    return parse_bins(rows,start,end)


def main(env):
    try:
        stage,subscription=selected_tier(env)
        minutes=int(env.get("DIAGNOSTIC_MINUTES","30"))
        start,end=window(datetime.now(timezone.utc),minutes)
        observed=delivery.deployed_identity(stage)
        queue=None
        bins={}
        unavailable=[]
        for phase,action in (("broker",lambda:queue_snapshot(stage,subscription)),
                             ("processing_telemetry",lambda:processing_bins(stage,subscription,start,end))):
            try:
                value=action()
                if phase=="broker": queue=value
                else: bins=value
            except (Unverified,KeyError,TypeError,ValueError) as error:
                unavailable.append({"phase":phase,"reason":str(error) if isinstance(error,Unverified) else "invalid aggregate response"})
        signals=classify(queue,bins,start,end,observed is not None)
        if queue is None and "no_configured_signal_observed" in signals:
            signals=["broker_unverified"]
        if unavailable and "no_configured_signal_observed" in signals:
            signals=["diagnostic_coverage_unverified"]
        print(json.dumps({"stage":stage,"observedCommit":observed[1] if observed else None,
            "completeWindow":{"start":iso(start),"end":iso(end)},"broker":queue,
            "metricBins":len(bins),"expectedBins":int((end-start)/BIN),"signals":signals,"unavailable":unavailable,
            "scope":"aggregate only; no invoice/provider outcome or automatic repair proven"},separators=(",",":")))
        return 1 if unavailable or observed is None else 0
    except (Unverified,KeyError,TypeError,ValueError):
        print('{"status":"unverified_diagnostic_target"}')
        return 1


if __name__=="__main__":
    raise SystemExit(main(os.environ))
