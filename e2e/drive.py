"""The end-to-end test of the sattle.me payment method in a real GrandNode (e2e/run.sh starts it).

It does what a merchant and a customer do, over HTTP, as a browser would: installs GrandNode on
LiteDB with its sample data, logs in as its admin, uploads the plugin's archive and the test-only
fake of the SDK (Misc.SattlemeE2e) in the admin area (Admin, Plugins, Upload), installs both,
enters an integration key and enables the method; then a guest orders a product with the Bitcoin
payment method (cart, GrandNode's one-page checkout), is sent by GrandNode to the plugin's payment
page, checks it (QR code, wallet link, invoice, headers, its script, refused without its secret),
has the fake pay the invoice, and sees the order paid: once through the page's status, once
through the scheduled task alone; the admin's Cancel is refused while an invoice can be paid, and
the customer's order page offers no "Cancel order" then (GrandNode's own order page, the customer's
cancellation turned on in its settings). A third order, of a product that does not ship, is paid
from the scheduled task alone: GrandNode completes it and sends its messages, which need the
store's contexts its scheduler does not give, and the plugin notes the payment. A fourth order,
with a minute to pay, ends unpaid, gets a new invoice from its payment page, which ends underpaid
on-chain: both pages say what came, the order's page offers neither "Cancel order" nor "Retry
payment", and the customer's cancellation is refused all the same. The order's notes and the
admin's tab say what came, each time.

Python's standard library only; run with `python3 -I`.
"""

import argparse
import hashlib
import html
import html.parser
import http.cookiejar
import json
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

# The specification's own vector (its relay, relay.example, is never reached: the fake answers).
KEY = (
    "sattleme_ck_qEVejHuCZpF4XMmBSw5p7iZYxCtm20XxzT1fnJ9VB8o."
    "uPTAz1d8bbQaw2Jx22Wwrga2vI2F8allY5NrPC3Aogk.cmVsYXkuZXhhbXBsZQ"
)
ADMIN_EMAIL = "admin@shop.example"
ADMIN_PASSWORD = "e2e-Admin-123!"
PRODUCT = "/ember-leather-weekender-bag"
# A product of GrandNode's sample data that does not ship (IsShipEnabled false, not a download):
# once paid, GrandNode completes its order at once, and sends the customer its "order completed".
UNSHIPPED = "/home-barista-online-workshop"


class Failure(Exception):
    """What the test found wrong."""


def check(condition, message):
    if not condition:
        raise Failure(message)


def step(message):
    print(f"[e2e] {message}", flush=True)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


class Response:
    def __init__(self, status, headers, body):
        self.status = status
        self.headers = headers
        self.body = body

    @property
    def text(self):
        return self.body.decode("utf-8", "replace")

    def json(self):
        return json.loads(self.text)

    @property
    def location(self):
        return self.headers.get("Location")


class Browser:
    """A browser of the shop: its cookies, no redirect followed unless asked, no proxy."""

    def __init__(self, base):
        self.base = base.rstrip("/")
        self.jar = http.cookiejar.CookieJar()
        self.opener = urllib.request.build_opener(
            urllib.request.ProxyHandler({}),
            urllib.request.HTTPCookieProcessor(self.jar),
            NoRedirect(),
        )

    def url(self, path):
        if path.startswith("http://") or path.startswith("https://"):
            parsed = urllib.parse.urlsplit(path)
            path = parsed.path + (("?" + parsed.query) if parsed.query else "")
        return self.base + path

    def request(self, method, path, data=None, headers=None, timeout=120):
        body = None
        all_headers = {"User-Agent": "sattleme-e2e", "Accept-Encoding": ""}
        all_headers.update(headers or {})
        if isinstance(data, (dict, list)):
            body = urllib.parse.urlencode(data, doseq=True).encode()
            all_headers.setdefault("Content-Type", "application/x-www-form-urlencoded")
        elif isinstance(data, bytes):
            body = data
        request = urllib.request.Request(self.url(path), data=body, headers=all_headers, method=method)
        try:
            with self.opener.open(request, timeout=timeout) as answer:
                return Response(answer.status, answer.headers, answer.read())
        except urllib.error.HTTPError as error:
            return Response(error.code, error.headers, error.read())

    def get(self, path, **options):
        return self.request("GET", path, **options)

    def post(self, path, data, **options):
        return self.request("POST", path, data=data, **options)

    def xhr(self, path, data):
        return self.post(path, data, headers={"X-Requested-With": "XMLHttpRequest", "Accept": "application/json"})

    def upload(self, path, fields, field, name, content):
        boundary = uuid.uuid4().hex
        parts = [
            f'--{boundary}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n{value}\r\n'.encode()
            for key, value in fields.items()
        ]
        parts.append(
            f'--{boundary}\r\nContent-Disposition: form-data; name="{field}"; filename="{name}"\r\n'
            f"Content-Type: application/zip\r\n\r\n".encode() + content + b"\r\n"
        )
        parts.append(f"--{boundary}--\r\n".encode())
        return self.request("POST", path, data=b"".join(parts),
                            headers={"Content-Type": f"multipart/form-data; boundary={boundary}"})


def token(text):
    match = re.search(r'name="__RequestVerificationToken" type="hidden" value="([^"]+)"', text)
    check(match is not None, "a form without its antiforgery token")
    return html.unescape(match.group(1))


class FormFields(html.parser.HTMLParser):
    """The fields a browser posts with the form that holds the field `marker`."""

    def __init__(self, marker):
        super().__init__(convert_charrefs=True)
        self.marker = marker
        self.forms = []
        self.current = None
        self.select = None
        self.textarea = None

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if tag == "form":
            self.current = {"action": attrs.get("action"), "fields": []}
            self.forms.append(self.current)
        elif self.current is None:
            return
        elif tag == "input" and attrs.get("name") and attrs.get("type", "text") not in ("submit", "button", "file", "image", "reset"):
            if attrs.get("type") in ("checkbox", "radio") and "checked" not in attrs:
                return
            self.current["fields"].append((attrs["name"], attrs.get("value") or ""))
        elif tag == "select" and attrs.get("name"):
            self.select = {"name": attrs["name"], "options": [], "selected": []}
        elif tag == "option" and self.select is not None:
            value = attrs.get("value") or ""
            self.select["options"].append(value)
            if "selected" in attrs:
                self.select["selected"].append(value)
        elif tag == "textarea" and attrs.get("name"):
            self.textarea = [attrs["name"], ""]

    def handle_data(self, data):
        if self.textarea is not None:
            self.textarea[1] += data

    def handle_endtag(self, tag):
        if tag == "select" and self.select is not None and self.current is not None:
            values = self.select["selected"] or self.select["options"][:1]
            self.current["fields"].extend((self.select["name"], value) for value in values)
            self.select = None
        elif tag == "textarea" and self.textarea is not None and self.current is not None:
            self.current["fields"].append(tuple(self.textarea))
            self.textarea = None
        elif tag == "form":
            self.current = None

    def form(self, text):
        self.feed(text)
        form = next((form for form in self.forms if any(name == self.marker for name, _ in form["fields"])), None)
        check(form is not None, f"no form with {self.marker}")
        return form


def view_model(text, name):
    match = re.search(r'<script type="application/json" data-grand-vm="' + re.escape(name) + r'">(.*?)</script>', text, re.S)
    return json.loads(match.group(1)) if match else None


def wait_up(base, path="/", seconds=600):
    end = time.time() + seconds
    while time.time() < end:
        try:
            if Browser(base).get(path, timeout=15).status in (200, 302):
                return
        except OSError:
            pass
        time.sleep(2)
    raise Failure(f"GrandNode does not answer {path}")


def restarted(base):
    """GrandNode stopped itself to restart (an upload, an installation): Docker starts it again."""
    time.sleep(5)
    wait_up(base)


def admin(base):
    browser = Browser(base)
    page = browser.get("/login")
    answer = browser.post("/login", {"__RequestVerificationToken": token(page.text), "Email": ADMIN_EMAIL,
                                     "Password": ADMIN_PASSWORD, "RememberMe": "false"})
    check(answer.status == 302, f"the admin's login: {answer.status}")
    return browser


def install(base, container):
    step("GrandNode's installation, on LiteDB, with its sample data")
    wait_up(base, "/install")
    browser = Browser(base)
    page = browser.get("/install")
    answer = browser.post("/install", {
        "__RequestVerificationToken": token(page.text), "AdminEmail": ADMIN_EMAIL, "AdminPassword": ADMIN_PASSWORD,
        "ConfirmPassword": ADMIN_PASSWORD, "DataProvider": "3", "InstallSampleData": "true", "Collation": "en",
        "CompanyName": "E2E Bakery", "ConnectionInfo": "false",
    }, timeout=1800)
    check("installed successfully" in answer.text, "GrandNode's installation failed")
    # "Please restart the application" (GrandNode's InstallController).
    subprocess.run(["docker", "restart", container], check=True, capture_output=True)
    wait_up(base)


def install_plugins(base, plugin, fake):
    for path in (plugin, fake):
        step(f"upload of {path.rsplit('/', 1)[-1]} (Admin, Plugins, Upload)")
        browser = admin(base)
        with open(path, "rb") as file:
            content = file.read()
        answer = browser.upload("/Admin/Plugin/UploadPlugin", {"__RequestVerificationToken": token(browser.get("/Admin/Plugin/List").text)},
                                "zippedFile", path.rsplit("/", 1)[-1], content)
        check(answer.status == 302, f"upload: {answer.status}")
        restarted(base)
    browser = admin(base)
    plugins = browser.post("/Admin/Plugin/ListSelect", {"__RequestVerificationToken": token(browser.get("/Admin/Plugin/List").text),
                                                        "page": 1, "pageSize": 100}).json()["Data"]
    ours = next((plugin for plugin in plugins if plugin["SystemName"] == "Payments.Sattleme"), None)
    check(ours is not None, "the uploaded plugin is not in GrandNode's list")
    check(ours["FriendlyName"] == "Bitcoin (sattle.me)" and ours["Version"] == "1.0.0" and ours["Group"] == "Payment methods",
          f"the plugin's description: {ours}")
    for name in ("Payments.Sattleme", "Misc.SattlemeE2e"):
        step(f"installation of {name}")
        browser = admin(base)
        answer = browser.post("/Admin/Plugin/Install", {"__RequestVerificationToken": token(browser.get("/Admin/Plugin/List").text),
                                                       "systemName": name})
        check(answer.status == 302, f"install: {answer.status}")
        restarted(base)
    browser = admin(base)
    plugins = browser.post("/Admin/Plugin/ListSelect", {"__RequestVerificationToken": token(browser.get("/Admin/Plugin/List").text),
                                                        "page": 1, "pageSize": 100}).json()["Data"]
    check(all(plugin["Installed"] for plugin in plugins if plugin["SystemName"] in ("Payments.Sattleme", "Misc.SattlemeE2e")),
          "the plugins are not installed")


def configure(base, minutes="15"):
    step(f"configuration: the integration key, the method enabled, minutes to pay: {minutes}")
    browser = admin(base)
    page = browser.get("/Admin/Sattleme/Configure")
    check(page.status == 200 and ("No key is saved." in page.text or minutes != "15"), f"the configuration page: {page.status}")
    language = re.search(r'name="Texts\[0\]\.LanguageId"[^>]*value="([^"]*)"', page.text) \
        or re.search(r'value="([^"]*)"[^>]*name="Texts\[0\]\.LanguageId"', page.text)
    answer = browser.post("/Admin/Sattleme/Configure", {
        "__RequestVerificationToken": token(page.text), "Enabled": ["true", "false"], "IntegrationKey": KEY if minutes == "15" else "",
        "RemoveKey": "false", "MinutesToPay": minutes, "DisplayOrder": "0", "AdditionalFee": "0",
        "AdditionalFeePercentage": "false", "Texts[0].LanguageId": language.group(1),
    })
    check(answer.status == 302, f"saving the settings: {answer.status}")
    page = browser.get("/Admin/Sattleme/Configure")
    check("A key is saved." in page.text, "the key was not saved")
    check(KEY[12:40] not in page.text, "the saved key is shown")
    check(re.search(r'<input checked="checked"[^>]*name="Enabled"', page.text) is not None, "the method is not enabled")
    field = re.search(r'<input id="IntegrationKey"[^>]*>', page.text).group(0)
    check('type="password"' in field and "value=" not in field, f"the key's field: {field}")


def let_customers_cancel(base):
    """GrandNode's "Cancel order" for the customer, off by default: Admin, Settings, Sales, the order settings."""
    step("the customer's own cancellation turned on (OrderSettings.UserCanCancelUnpaidOrder)")
    browser = admin(base)
    page = browser.get("/Admin/Setting/Sales")
    check(page.status == 200, f"the sales settings: {page.status}")
    form = FormFields("OrderSettings.UserCanCancelUnpaidOrder").form(page.text)
    fields = [(name, value) for name, value in form["fields"] if name != "OrderSettings.UserCanCancelUnpaidOrder"]
    fields += [("OrderSettings.UserCanCancelUnpaidOrder", "true"), ("OrderSettings.UserCanCancelUnpaidOrder", "false")]
    body = urllib.parse.urlencode(fields).encode()
    answer = browser.request("POST", form["action"] or "/Admin/Setting/Sales", data=body,
                             headers={"Content-Type": "application/x-www-form-urlencoded"})
    check(answer.status == 302, f"saving the sales settings: {answer.status}")
    page = browser.get("/Admin/Setting/Sales")
    field = re.search(r'<input[^>]*name="OrderSettings\.UserCanCancelUnpaidOrder"[^>]*>', page.text).group(0)
    check("checked" in field, f"the customer's cancellation is not on: {field}")


def place_order(base, minutes=15, product_path=PRODUCT, ships=True):
    """A guest's order with the Bitcoin method; its payment page, as GrandNode sends the guest there."""
    browser = Browser(base)
    product = browser.get(product_path)
    check(product.status == 200, f"the product {product_path}: {product.status}")
    attributes = view_model(product.text, "productAttributes")
    if attributes is None:
        # A product without attributes has no view model of them: its id is that of its quantity field.
        found = re.search(r'EnteredQuantity_([0-9a-f]{24})', product.text)
        check(found is not None, f"no product id on {product_path}")
        attributes = {"productId": found.group(1), "attributes": []}
    product_id = attributes["productId"]
    form = {"__RequestVerificationToken": token(product.text), "EnteredQuantity": "1", f"addtocart_{product_id}.EnteredQuantity": "1"}
    for attribute in attributes["attributes"]:
        if attribute["Values"]:
            value = next((value for value in attribute["Values"] if value.get("IsPreSelected")), attribute["Values"][0])
            form[f"attributes[{attribute['Id']}]"] = value["Id"]
    answer = browser.xhr(f"/addproducttocart/details/{product_id}/1", form)
    check(answer.json().get("success") is True, f"add to cart: {answer.text[:200]}")
    cart = browser.get("/cart")
    form = {"__RequestVerificationToken": token(cart.text)}
    for attribute in view_model(cart.text, "shoppingCart")["model"]["CheckoutAttributes"]:
        if attribute["Values"]:
            value = next((value for value in attribute["Values"] if value.get("IsPreSelected")), attribute["Values"][0])
            form[f"attributes[{attribute['Id']}]"] = value["Id"]
    browser.xhr("/shoppingcart/checkoutattributechange", form)

    checkout = browser.get("/checkout/")
    check(checkout.status == 200, f"the checkout: {checkout.status} {checkout.location}")
    secret = token(checkout.text)
    countries = re.findall(r'<option value="([0-9a-f]{24})"[^>]*>([^<]+)<', checkout.text)
    country = next(identifier for identifier, name in countries if name.strip() == "United States")
    states = [state for state in browser.get(f"/country/getstatesbycountryid?countryId={country}&addSelectStateItem=false",
                                             headers={"X-Requested-With": "XMLHttpRequest"}).json() if state.get("id")]
    address = {"FirstName": "Anna", "LastName": "Muster", "Email": "anna@example.org", "Address1": "812 NW Couch Street",
               "City": "Portland", "ZipPostalCode": "97209", "CountryId": country, "PhoneNumber": "5035550100",
               "StateProvinceId": states[0]["id"]}
    if ships:
        form = {"__RequestVerificationToken": secret, "BillToTheSameAddress": "true"}
        form.update({"ShippingNewAddress." + key: value for key, value in address.items()})
        answer = browser.xhr("/Checkout/SaveShipping", form).json()
        check(answer.get("goto_section") == "shipping_method", f"the address: {answer.get('model_state')}")
        answer = browser.xhr("/Checkout/SaveShippingMethod", {"__RequestVerificationToken": secret, "shippingoption": "Ground:Shipping.FixedRate"}).json()
    else:
        # Nothing to ship: the billing address, then the payment method (CheckoutController.SaveBilling).
        form = {"__RequestVerificationToken": secret}
        form.update({"BillingNewAddress." + key: value for key, value in address.items()})
        answer = browser.xhr("/Checkout/SaveBilling", form).json()
        check(answer.get("goto_section") == "payment_method", f"the billing address: {json.dumps(answer)[:400]}")
    methods = answer["update_section"]["model"]["PaymentMethods"]
    ours = next((method for method in methods if method["PaymentMethodSystemName"] == "Payments.Sattleme"), None)
    check(ours is not None, f"the method is not offered: {[method['PaymentMethodSystemName'] for method in methods]}")
    check(ours["Name"] == "Bitcoin" and ours["LogoUrl"] == "/Plugins/Payments.Sattleme/logo.png", f"the method at checkout: {ours}")
    answer = browser.xhr("/Checkout/SavePaymentMethod", {"__RequestVerificationToken": secret, "paymentmethod": "Payments.Sattleme"}).json()
    check(answer.get("goto_section") == "payment_info", f"the payment method: {answer}")
    info = browser.get(answer["update_section"]["model"]["PaymentUrl"])
    you_have = "You have 1 minute." if minutes == 1 else f"You have {minutes} minutes."
    check(you_have in info.text and "<script" not in info.text, f"the method's payment info step: {info.text[:400]}")
    browser.xhr("/Checkout/SavePaymentInfo", {"__RequestVerificationToken": secret})
    answer = browser.xhr("/Checkout/ConfirmOrder", {"__RequestVerificationToken": secret}).json()
    check("redirect" in answer, f"the order was not placed: {json.dumps(answer)[:400]}")
    redirect = browser.get(answer["redirect"])
    check(redirect.status == 302 and redirect.location.startswith("/sattleme/pay/"), f"GrandNode's redirection: {redirect.status} {redirect.location}")
    return browser, redirect.location


def orders(base):
    browser = admin(base)
    return browser.post("/Admin/Order/OrderList", {"__RequestVerificationToken": token(browser.get("/Admin/Order/List").text),
                                                   "page": 1, "pageSize": 50}).json()["Data"]


def references(base):
    return Browser(base).get("/e2e-sattleme/references").json()


def pay(base, reference):
    check(Browser(base).post(f"/e2e-sattleme/pay/{reference}", {}).status == 200, f"the fake did not pay {reference}")


def underpay(base, reference, sats):
    check(Browser(base).post(f"/e2e-sattleme/underpay/{reference}/{sats}", {}).status == 200, f"the fake did not underpay {reference}")


def wait_phase(browser, page_url, phase, seconds):
    """The page's status, asked every few seconds as its script does, until it says `phase`."""
    end = time.time() + seconds
    while time.time() < end:
        status = browser.get(page_url.replace("/pay/", "/status/")).json()
        if status["phase"] == phase:
            return
        time.sleep(6)
    raise Failure(f"the payment page never said {phase}: {status}")


def order_page(browser, order):
    """The customer's page of the order: its Bitcoin block, and GrandNode's own buttons."""
    page = browser.get(f"/orderdetails/{order['Id']}")
    check(page.status == 200 and "Bitcoin payment:" in page.text, f"the customer's order page: {page.status}")
    return page.text, "cancel-unpaid-order-button" in page.text, 'name="repost-payment"' in page.text


def admin_notes(base, order):
    shop_admin = admin(base)
    edit = shop_admin.get(f"/Admin/Order/Edit/{order['Id']}")
    notes = shop_admin.post("/Admin/Order/OrderNotesSelect", {"__RequestVerificationToken": token(edit.text), "orderId": order["Id"],
                                                             "page": 1, "pageSize": 50}).json()["Data"]
    return edit.text, [note["Note"] for note in notes]


def check_page(base, browser, page_url):
    step("the payment page")
    page = browser.get(page_url)
    check(page.status == 200, f"the payment page: {page.status}")
    check(page.headers.get("Cache-Control") == "no-store, no-cache, max-age=0", "the page may be cached")
    check(page.headers.get("X-Robots-Tag") == "noindex, nofollow", "the page may be indexed")
    check(page.headers.get("Referrer-Policy") == "no-referrer", "the page sends its address as referrer")
    text = page.text
    check('<meta name="robots" content="noindex, nofollow">' in text, "no robots meta")
    check(re.search(r'<a class="sattleme-pay-qr" href="bitcoin:[^"]+"[^>]*><svg ', text) is not None, "no QR code linking the wallet")
    check(re.search(r'<textarea[^>]*id="sattleme-lightning"[^>]*>lnbc', text) is not None, "no Lightning invoice")
    check('value="bc1p' in text, "no deposit address")
    check("$289.00" in text and "289,000 sats" in text and "0.00289 BTC" in text, "the amounts")
    check('<script defer="" src="/Plugins/Payments.Sattleme/Content/pay.js"></script>' in text, "the page's script is not the plugin's file")
    block = text[text.find('id="sattleme-pay"'):]
    block = block[:block.find("</main>")] if "</main>" in block else block
    check("<script" not in block, "a script inline in the page's block")
    check('action="/sattleme/check/' in block and "@Html" not in block, "no button for a browser without JavaScript")
    for file in ("Content/pay.js", "Content/pay.css", "logo.png"):
        check(Browser(base).get(f"/Plugins/Payments.Sattleme/{file}").status == 200, f"{file} is not served")
    guid = page_url.split("/")[3].split("?")[0]
    check(Browser(base).get(f"/sattleme/pay/{guid}").status == 404, "the page opens without its secret")
    check(Browser(base).get(f"/sattleme/pay/{guid}?k=" + "0" * 64).status == 404, "the page opens with another secret")
    status = browser.get(page_url.replace("/pay/", "/status/")).json()
    check(status.get("phase") == "open" and set(status) == {"phase", "version"}, f"the status: {status}")


def wait_paid(base, number, seconds):
    end = time.time() + seconds
    while time.time() < end:
        order = next(order for order in orders(base) if order["OrderNumber"] == number)
        if order["PaymentStatus"] == "Paid":
            return order
        time.sleep(10)
    raise Failure(f"order {number} was not marked paid within {seconds} s")


def check_order(base, browser, order, reference, by_task):
    page = browser.get(f"/orderdetails/{order['Id']}")
    check("Bitcoin payment:" in page.text and "paid." in page.text, "the customer's order page has no Bitcoin block")
    shop_admin = admin(base)
    edit = shop_admin.get(f"/Admin/Order/Edit/{order['Id']}")
    check("Bitcoin payment (sattle.me)" in edit.text and reference in edit.text, "the admin's order page has no Bitcoin tab")
    check("289,000 sats (0.00289 BTC), 289.00 USD" in edit.text, "the admin's tab does not show the invoice's amount")
    check("<td>0 sats</td>" not in edit.text, "the admin's tab shows an on-chain amount of 0 for a Lightning payment")
    check("<td>289,000 sats, in Lightning (its Lightning invoice)</td>" in edit.text, "the admin's tab does not say what came in Lightning")
    # The fake's proof of payment, and the payment hash it proves (the invoice's own).
    proven = hashlib.sha256(bytes.fromhex("1" * 64)).hexdigest()
    check(re.search(r"Payment hash \(SHA-256 of the preimage\):\s*<code>" + proven + r"</code>\s*\(this invoice&#x27;s Lightning invoice\)",
                    edit.text) is not None, "the admin's tab does not show the payment hash the proof proves")
    notes = shop_admin.post("/Admin/Order/OrderNotesSelect", {"__RequestVerificationToken": token(edit.text), "orderId": order["Id"],
                                                             "page": 1, "pageSize": 50}).json()["Data"]
    texts = [note["Note"] for note in notes]
    check(f"Bitcoin invoice {reference} made: 289,000 sats." in texts, f"no note of the invoice: {texts}")
    check(f"Bitcoin invoice {reference} paid in Lightning: its Lightning invoice of 289,000 sats." in texts, f"no note of the payment: {texts}")
    check("Order has been marked as paid" in texts, "not marked paid through GrandNode's MarkAsPaidCommand")
    check(not any("bc1p" in text or "lnbc" in text for text in texts), f"an address or an invoice in a note: {texts}")
    check(order["OrderStatus"] == "Processing", f"order status {order['OrderStatus']}")
    step(f"order {order['OrderNumber']} paid{' by the scheduled task alone' if by_task else ' through the page'}: {reference}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", required=True)
    parser.add_argument("--container", required=True)
    parser.add_argument("--plugin", required=True)
    parser.add_argument("--fake", required=True)
    arguments = parser.parse_args()
    base = arguments.base

    install(base, arguments.container)
    install_plugins(base, arguments.plugin, arguments.fake)
    configure(base)
    let_customers_cancel(base)

    step("a guest's first order")
    browser, page_url = place_order(base)
    check_page(base, browser, page_url)
    reference = references(base)[-1]
    pay(base, reference)
    # The page's script asks the status every few seconds; the server checks at most every 5 s.
    time.sleep(6)
    status = browser.get(page_url.replace("/pay/", "/status/")).json()
    check(status["phase"] == "paid", f"the status after the payment: {status}")
    check("Thank you: your order is paid." in browser.get(page_url).text, "the page does not say paid")
    check_order(base, browser, next(order for order in orders(base) if order["OrderNumber"] == 1), reference, False)

    step("a guest's second order, paid while nobody looks at its page")
    browser, page_url = place_order(base)
    order = next(order for order in orders(base) if order["OrderNumber"] == 2)
    _, cancel, retry = order_page(browser, order)
    check(not cancel, "the customer's order page offers Cancel order while its invoice can be paid")
    check(retry, "the customer's order page does not offer Retry payment while its invoice can be paid")
    shop_admin = admin(base)
    edit = shop_admin.get(f"/Admin/Order/Edit/{order['Id']}")
    check("cannot be cancelled before then" in edit.text, "the admin's order page does not warn")
    shop_admin.post(f"/Admin/Order/CancelOrder/{order['Id']}", {"__RequestVerificationToken": token(edit.text)})
    order = next(order for order in orders(base) if order["OrderNumber"] == 2)
    check(order["OrderStatus"] == "Pending", "the admin cancelled an order whose invoice can be paid")
    reference = references(base)[-1]
    pay(base, reference)
    order = wait_paid(base, 2, 180)
    check_order(base, browser, order, reference, True)

    unshipped_order(base, arguments.container)
    underpaid_order(base)
    step("done")


def unshipped_order(base, container):
    step("a guest's order of a product that does not ship, paid while nobody looks at its page")
    place_order(base, product_path=UNSHIPPED, ships=False)
    number = max(order["OrderNumber"] for order in orders(base))
    reference = references(base)[-1]
    pay(base, reference)
    # Paid from the scheduled task alone: GrandNode completes the order (nothing to ship) and sends
    # its messages, which need the store's contexts GrandNode 2.4.1's scheduler does not give.
    order = wait_paid(base, number, 180)
    end = time.time() + 120
    while order["OrderStatus"] != "Complete" and time.time() < end:
        time.sleep(5)
        order = next(order for order in orders(base) if order["OrderNumber"] == number)
    check(order["OrderStatus"] == "Complete", f"order {number}: {order['OrderStatus']}")
    _, texts = admin_notes(base, order)
    check(f"Bitcoin invoice {reference} paid in Lightning: its Lightning invoice of 45,000 sats." in texts,
          f"no note of the payment: {texts}")
    check(sum(text.startswith(f"Bitcoin invoice {reference} paid") for text in texts) == 1, f"the payment noted twice: {texts}")
    logs = subprocess.run(["docker", "logs", container], capture_output=True, text=True)
    check("failed: apply" not in logs.stdout + logs.stderr, "a check of the plugin failed to apply what it found (GrandNode's log)")
    step(f"order {number} paid by the scheduled task alone, and complete: {reference}")


def underpaid_order(base):
    configure(base, minutes="1")
    step("a guest's order with a minute to pay: it ends unpaid, then its new invoice ends underpaid")
    browser, page_url = place_order(base, minutes=1)
    number = max(order["OrderNumber"] for order in orders(base))
    order = next(order for order in orders(base) if order["OrderNumber"] == number)
    first = references(base)[-1]
    # Its end, its grace period (120 s), then the check that knows it ended unpaid.
    wait_phase(browser, page_url, "expired", 330)
    text, cancel, retry = order_page(browser, order)
    check(cancel and retry, "ended with nothing received: the customer may cancel, or pay again")
    page = browser.get(page_url)
    form = re.search(r'<form method="post" action="([^"]+)" class="sattleme-pay-new">', page.text)
    check(form is not None, "the payment page offers no new invoice")
    answer = browser.post(html.unescape(form.group(1)), {"__RequestVerificationToken": token(page.text),
                                                       "k": page_url.split("k=")[1]})
    check(answer.status == 302, f"the new invoice: {answer.status}")
    second = references(base)[-1]
    check(second != first, "no new invoice was made")

    underpay(base, second, 100_000)
    wait_phase(browser, page_url, "underpaid", 60)
    check("100,000 of 289,000 sats came on-chain" in browser.get(page_url).text, "the page does not show the rest to pay")
    wait_phase(browser, page_url, "expired", 330)
    check("Only 100,000 of 289,000 sats came in time" in browser.get(page_url).text, "the payment page does not say what came")
    text, cancel, retry = order_page(browser, order)
    check("only 100,000 of 289,000 sats came in time" in text, "the order's page does not say what came")
    check(not cancel and not retry and "/sattleme/pay/" not in text,
          "the order's page offers Cancel order, Retry payment or the payment page after an underpayment")
    browser.get(f"/orderdetails/cancel/{order['Id']}")
    order = next(order for order in orders(base) if order["OrderNumber"] == number)
    check(order["OrderStatus"] == "Pending", "the customer cancelled an order whose underpayment reached the wallet")
    edit, texts = admin_notes(base, order)
    check(f"Bitcoin invoice {first} ended unpaid." in texts, f"no note of the first invoice's end: {texts}")
    check(f"Bitcoin invoice {second} ended underpaid: 100,000 of 289,000 sats came and reached your wallet. "
          "The order is not paid: settle it with the customer." in texts, f"no note of the underpayment: {texts}")
    check(any(text.startswith("The order was not cancelled: bitcoin came for it") for text in texts), f"no note of the refusal: {texts}")
    check("<td>100,000 sats</td>" in edit, "the admin's tab does not say what came")
    check("Ended underpaid" in edit and "Ended unpaid" in edit, "the admin's tab does not say how each invoice ended")
    check("those of the deposit address, on its page:" in edit
          and 'href="https://mempool.space/address/bc1p' in edit, "the admin's tab does not lead to the underpayment's transactions")
    step(f"order {number} ended underpaid, kept from the customer's cancellation: {second}")


if __name__ == "__main__":
    try:
        main()
    except Failure as failure:
        print(f"[e2e] FAILED: {failure}", file=sys.stderr)
        sys.exit(1)
