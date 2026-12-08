"""Exercise the running Development API against a fresh store."""
import concurrent.futures
import json
import os
import urllib.error
import urllib.parse
import urllib.request
import uuid

BASE = os.environ.get("CREDIT_SCORE_API", "http://127.0.0.1:5180")


def api(method, route, role, body=None, expected=200):
    headers = {"Authorization": f"Bearer dev-{role}", "Content-Type": "application/json"}
    request = urllib.request.Request(BASE + "/api/v1" + route, headers=headers,
                                     data=json.dumps(body).encode() if body is not None else None, method=method)
    try:
        response = urllib.request.urlopen(request, timeout=20)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        raw = response.read()
        data = json.loads(raw) if raw else None
        assert response.status == expected, (method, route, response.status, data)
        if expected >= 400:
            assert response.headers.get_content_type() == "application/problem+json", (expected, response.headers)
        return data


def request(account="0345512008", **fields):
    return dict(organizationCode="JBPLC", requestId=str(uuid.uuid4()), accountNo=account,
                aggregate_emi_of_other_bank="30000", aggregate_card_limit_of_other_bank="500000",
                fields={"segment": "EMPLOYEE"}, **fields)


route = "/scoring/evaluate"
query = "?org=JBPLC"
original = request()
with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
    results = list(pool.map(lambda _: api("POST", route, "operator", original), range(8)))
first = results[0]
assert all(first == result for result in results)
assert (first["eligibleAmount"], first["grade"], first["limitDriver"], first["score"]) == (
    20000, "B", "CATEGORY_CAP:REPAYMENT_HISTORY", 72)
assert first["account"] == "••••2008"
api("POST", route, "operator", dict(original, accountNo="123"), 409)
history = api("GET", "/scoring/evaluations" + query + "&account=" + original["accountNo"], "operator")
assert sum(row["evaluationId"] == original["requestId"] for row in history) == 1
print("PASS configured cap, masked history, idempotent concurrent duplicates and payload conflicts")

api("POST", route, "operator", request(requestedAmount=None), 400)
api("POST", route, "operator", request(requestedAmount=20000), 400)
api("POST", route, "operator", dict(request(), accountNo="abc"), 400)
api("POST", route, "designer", request(), 403)
api("POST", route, "operator", dict(request(), organizationCode="UNKNOWN"), 404)
api("POST", route, "demo", original, 403)
api("GET", "/scoring/evaluations" + query, "demo", expected=403)
detail = f'/scoring/evaluations/{original["requestId"]}'
api("GET", detail + "?org=PADMA", "demo", expected=404)
demo = api("POST", route, "demo", dict(organizationCode="PADMA", accountNo="0345512008",
                                       requestId=original["requestId"]))
assert demo["eligibleAmount"] == 500000 and demo["organizationCode"] == "PADMA"
print("PASS strict eligibility input, role checks and tenant isolation")

for account, status in [("0000000001", "INCOMPLETE"), ("0000000002", "INCOMPLETE"),
                        ("0000000003", "DECLINED"), ("0000000004", "REFERRED")]:
    result = api("POST", route, "operator", request(account))
    assert (result["status"], result["eligibleAmount"]) == (status, 0), result
    if status == "INCOMPLETE":
        assert "salary" in result["missingFacts"]
print("PASS missing facts, source timeout, decline and referral return zero")

change = api("POST", "/admin/changes" + query, "maker-dual", {})
base = f'/admin/changes/{change["id"]}'
invalid = dict(change["scorecard"], step=0)
api("PUT", base + query, "designer", {"scorecard": invalid})
api("POST", base + "/validate" + query, "designer", expected=400)
card = change["scorecard"]
next_cap = next(rule for cat in card["categories"] if cat["code"] == "REPAYMENT_HISTORY" for rule in cat["rules"])
next_cap["cap"] = 15000
api("PUT", base + query, "designer", {"scorecard": card})
api("POST", base + "/validate" + query, "designer")
simulation = api("POST", "/admin/simulate", "designer", {"request": request(), "changeId": change["id"]})
assert simulation["eligibleAmount"] == 15000
api("POST", base + "/submit" + query, "designer")
assert api("POST", route, "operator", request())["eligibleAmount"] == 20000
api("POST", base + "/approve" + query, "maker-dual", {}, 403)
approved = api("POST", base + "/approve" + query, "approver", {})
assert approved["checker"] == "checker"
new = api("POST", route, "operator", request())
assert (new["eligibleAmount"], new["configVersion"]) == (15000, first["configVersion"] + 1)
api("POST", detail + "/replay" + query, "operator", expected=403)
replay = api("POST", detail + "/replay" + query, "auditor")
assert replay["matches"] and replay["configHash"] == first["configHash"]
assert replay["result"]["eligibleAmount"] == 20000
assert api("POST", route, "operator", original) == first
audit = api("GET", "/admin/audit" + query, "auditor")
assert audit[0]["action"] == "APPROVE" and audit[0]["afterHash"] == new["configHash"]
rejection = api("POST", "/admin/changes" + query, "designer", {})
reject = f'/admin/changes/{rejection["id"]}'
api("POST", reject + "/submit" + query, "designer")
api("POST", reject + "/reject" + query, "approver", {}, 400)
assert api("POST", reject + "/reject" + query, "approver", {"note": "Fixture rejection"})["state"] == "REJECTED"
assert api("GET", "/admin/config/live" + query, "designer")["configVersion"] == new["configVersion"]
print("PASS draft validation, simulation, maker-checker, publishing, audit, rejection and historical replay")
