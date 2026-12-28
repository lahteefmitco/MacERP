"""Run only on disposable demo databases. Replaces the ALPHA licence."""
import datetime as dt
import json, os, secrets, subprocess, time, urllib.request, urllib.error

# Count HTTP assertions. This is the optional hosted regression suite for disposable ALPHA/BETA databases, not the basic mac.sh test.
count = 0
# Helper builds a request, optionally sends JSON and a bearer token, and asserts the exact status code. Treat expected unsuccessful HTTP responses as test results.
def call(path, token=None, body=None, expected=200, method=None):
    global count
    headers = {"Content-Type":"application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    req = urllib.request.Request("http://127.0.0.1:5080/"+path,
        json.dumps(body).encode() if body is not None else None, headers, method=method)
    try:
        response = urllib.request.urlopen(req, timeout=10)
    except urllib.error.HTTPError as error:
        response = error
    # Close each response after validating it. Parse JSON only for HTTP 200.
    with response:
        if response.status != expected:
            raise RuntimeError(f"{path} expected {expected}, got {response.status}")
        count += 1
        return json.load(response) if expected == 200 else None

# Construct the DTO expected by both login endpoints.
def creds(login, password):
    return dict(login=login,password=password)

# Use the matching company credential from the environment and return its app token.
def app(code, status=200):
    result = call("auth/app/"+code,None,creds("app",os.environ[code+"_APP"]),status)
    if result:
        return result["appToken"]

# Use the current refresh token to request a new pair.
def refresh(pair, status=200):
    return call("auth/refresh", None, dict(refreshToken=pair["refreshToken"]),status)

# Invoke the trusted operator command rather than editing database rows directly. check=True fails the test on command failure.
def license_until(date):
    subprocess.run(["dotnet","bin/Debug/net11.0/ERP.dll","license","ALPHA",
        date.strftime("%Y-%m-%dT%H:%M:%SZ")],check=True)

# Test distinct companies and two-stage login. Invalid app/user token combinations must fail.
a,b = app("ALPHA"),app("BETA")
admin = creds("admin",os.environ["ALPHA_ADMIN"])
call("auth/user",None,admin,401)
call("auth/user",b,admin,401)
call("erp/me",a,expected=403)
pa = call("auth/user",a,admin)
ta = pa["accessToken"]
tb = call("auth/user",b,creds("admin",os.environ["BETA_ADMIN"]))["accessToken"]
call("auth/user",ta,admin,403)
assert call("erp/me",ta)["companyId"] != call("erp/me",tb)["companyId"]
# Create a product in ALPHA and verify it appears only in ALPHA, not BETA.
product = call("erp/products",ta,dict(name="Pencil",price=8))["id"]
assert product in [row["id"] for row in call("erp/products",ta)]
assert product not in [row["id"] for row in call("erp/products",tb)]
print("PASS login stages and database isolation")
# Create a random employee to test admin authorization, deactivation, reactivation and deletion. Prior access and refresh tokens must stop working.
employee = creds(secrets.token_hex(6),secrets.token_hex(16))
uid = call("erp/users",ta,employee)["id"]
u = call("auth/user",a,employee)
call("erp/users",u["accessToken"],employee,403)
call("erp/users/"+uid+"/enabled/false",ta,expected=204,method="PUT")
call("erp/me",u["accessToken"],expected=401)
refresh(u,401)
call("auth/user",a,employee,401)
call("erp/users/"+uid+"/enabled/true",ta,expected=204,method="PUT")
call("erp/me",u["accessToken"],expected=401)
u = call("auth/user",a,employee)
call("erp/users/"+uid,ta,expected=204,method="DELETE")
refresh(u,401)
call("erp/me",u["accessToken"],expected=401)
call("auth/user",a,employee,401)
print("PASS admin permissions, disable, re-enable and delete")
# Rotate a refresh token, then replay the old token. The entire associated session must be revoked.
rotated = refresh(pa)
call("erp/me",rotated["accessToken"])
refresh(pa,401)
call("erp/me",rotated["accessToken"],expected=401)
refresh(rotated,401)
# Obtain a fresh user session to test explicit logout.
p = call("auth/user",a,admin)
call("auth/logout",p["accessToken"],{},204)
refresh(p,401)
call("erp/me",p["accessToken"],expected=401)
print("PASS refresh rotation, replay and logout")
now = lambda: dt.datetime.now(dt.timezone.utc)
try:
    # Use a short real expiry interval, then verify each ALPHA endpoint denies access while BETA stays available.
    end = now()+dt.timedelta(seconds=8)
    license_until(end)
    a = app("ALPHA")
    p = call("auth/user",a,admin)
    call("erp/me",p["accessToken"])
    time.sleep(max(0,(end-now()).total_seconds())+0.2)
    app("ALPHA",401)
    call("auth/user",a,admin,401)
    call("erp/me",p["accessToken"],expected=401)
    refresh(p,401)
    call("erp/me",tb)
finally:
    # Restore a future licence deadline even if a preceding assertion failed. Old tokens must still fail because the stamp changed.
    license_until(now()+dt.timedelta(days=30))
call("erp/me",p["accessToken"],expected=401)
app("ALPHA")
print("PASS natural licence expiry and renewal,",count,"HTTP checks")
