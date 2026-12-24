"""Unified certificate renewal for this host's three local certificate stores.

1. Domain Let's Encrypt leaf (`sts2.flandretiamat.dpdns.org`) in %LOCALAPPDATA%/CouchCoop/https/server.pem
   via Let's Encrypt ACME v2 DNS-01 against the Cloudflare zone (30-day window unless --force).
2. local-ip.co secure-origin cache (`*.my.local-ip.co`) in %LOCALAPPDATA%/SlayTheSpire2/couch-coop/secure-cert/
   (server.pem leaf + server.key key + intermediates.pem matching issuer). Refreshed from local-ip.co whenever
   upstream is newer or the cached bundle is expired/mismatched. Leaf signature and key match are verified.
3. Direct-IP leaf (`CN=CouchCoop Direct IP`) in direct-ip-identity/identity.json, re-signed under the UNCHANGED
   local authority PKCS12 stored in the same file, using the exact DirectIpCertificates.CreateLeaf rules and
   the exact IdentityDocument JSON shape (Version, Authority PKCS12 b64, Leaf PKCS12 b64). Keeping Authority
   unchanged means devices that already trust the root CA do not need to reinstall trust.

Each step runs independently: a failure in one step is reported and never prevents the other steps from running.
"""
from pathlib import Path
import argparse
import base64
import datetime as dt
import json
import os
import re
import shutil
import sys
import time
import traceback

import requests
import josepy
from acme import client, challenges, messages
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization as ser
from cryptography.hazmat.primitives.asymmetric import rsa, ec, padding
from cryptography.hazmat.primitives.serialization import pkcs12
from cryptography.hazmat.primitives.asymmetric.types import PrivateKeyTypes
from cryptography.x509.oid import NameOID, ExtendedKeyUsageOID, ExtensionOID, AuthorityInformationAccessOID

UTC = dt.timezone.utc
DOMAIN_DEFAULT = "sts2.flandretiamat.dpdns.org"
SERVER_AUTH_OID = x509.ObjectIdentifier("1.3.6.1.5.5.7.3.1")


def now_utc():
    return dt.datetime.now(UTC)


def pem(key):
    return key.private_bytes(ser.Encoding.PEM, ser.PrivateFormat.PKCS8, ser.NoEncryption())


def first_pem_block(text, kind="CERTIFICATE"):
    m = re.search(r"-----BEGIN " + kind + r"-----[\s\S]*?-----END " + kind + r"-----", text)
    if not m:
        raise RuntimeError(f"no {kind} PEM block found")
    return m.group(0)


def all_pem_certs(text):
    return [x509.load_pem_x509_certificate(b.encode("ascii")) for b in re.findall(
        r"-----BEGIN CERTIFICATE-----[\s\S]*?-----END CERTIFICATE-----", text)]


def key_matches_cert(key, cert):
    if isinstance(key, rsa.RSAPrivateKey) and isinstance(cert.public_key(), rsa.RSAPublicKey):
        return key.public_key().public_numbers() == cert.public_key().public_numbers()
    if isinstance(key, ec.EllipticCurvePrivateKey) and isinstance(cert.public_key(), ec.EllipticCurvePublicKey):
        return key.public_key().public_numbers() == cert.public_key().public_numbers()
    return False


def verify_cert_signature(child, issuer_cert):
    pub = issuer_cert.public_key()
    if isinstance(pub, rsa.RSAPublicKey):
        pub.verify(child.signature, child.tbs_certificate_bytes, padding.PKCS1v15(), child.signature_hash_algorithm)
    elif isinstance(pub, ec.EllipticCurvePublicKey):
        pub.verify(child.signature, child.tbs_certificate_bytes, ec.ECDSA(child.signature_hash_algorithm))
    else:
        raise RuntimeError("unsupported issuer public key type")
    if child.issuer != issuer_cert.subject:
        raise RuntimeError("issuer subject mismatch")


def atomic_write(path: Path, data: bytes):
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = path.with_name(path.name + ".tmp-" + str(os.getpid()))
    temp.write_bytes(data)
    os.replace(temp, path)


def make_backup_dir(folder: Path, label: str):
    stamp = dt.datetime.now().strftime("%Y%m%d-%H%M%S")
    bdir = folder / f"{label}-backup-{stamp}"
    bdir.mkdir(parents=True, exist_ok=False)
    return bdir


def domain_not_due(target: Path, name: str, force: bool):
    if not target.exists():
        return False
    old = x509.load_pem_x509_certificate(target.read_bytes())
    if old.not_valid_after_utc > now_utc() + dt.timedelta(days=30) and not force:
        print(f"[domain] {name} valid until {old.not_valid_after_utc.isoformat()} (>30 days left) - skip", flush=True)
        return True
    return False


def renew_domain(key_file: str | None, name: str, force: bool, dry_run: bool):
    folder = Path(os.environ["LOCALAPPDATA"]) / "CouchCoop" / "https"
    target = folder / "server.pem"
    account = folder / "account.key"
    print(f"[domain] target {target}", flush=True)
    if domain_not_due(target, name, force):
        return
    if dry_run:
        print("[domain] DRY RUN: would issue ACME certificate via Cloudflare DNS-01 (network order skipped)", flush=True)
        return
    if not key_file or not Path(key_file).is_file():
        raise RuntimeError(f"Cloudflare token file not found: {key_file}")

    data = Path(key_file).read_text(encoding="utf-8-sig")
    tokens = re.findall(r"cfut_[a-zA-Z0-9_-]+", data)
    if not tokens:
        raise RuntimeError("no cfut_ token found in the key file")
    token = tokens[-1]
    base = "https://api.cloudflare.com/client/v4/zones/946c0c626d5672bf24212cc08978af90/dns_records"

    def cf(method, suffix="", **kwargs):
        r = requests.request(method, base + suffix, headers={"Authorization": "Bearer " + token},
                             timeout=20, allow_redirects=False, **kwargs)
        r.raise_for_status()
        body = r.json()
        if not body["success"]:
            raise RuntimeError(f"Cloudflare rejected request: {body.get('errors')}")
        return body["result"]

    if not account.exists():
        atomic_write(account, pem(rsa.generate_private_key(public_exponent=65537, key_size=2048)))
    key = josepy.JWKRSA(key=ser.load_pem_private_key(account.read_bytes(), None))
    net = client.ClientNetwork(key, timeout=25)
    ac = client.ClientV2(client.ClientV2.get_directory("https://acme-v02.api.letsencrypt.org/directory", net), net)
    try:
        net.account = ac.new_account(messages.NewRegistration.from_data(terms_of_service_agreed=True))
    except client.errors.ConflictError as err:
        net.account = ac.query_registration(messages.RegistrationResource(uri=err.location, body=messages.Registration()))

    challenge_name = "_acme-challenge." + name
    leaf = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    csr = (x509.CertificateSigningRequestBuilder().subject_name(x509.Name([]))
           .add_extension(x509.SubjectAlternativeName([x509.DNSName(name)]), False)
           .sign(leaf, hashes.SHA256()))
    order = ac.new_order(csr.public_bytes(ser.Encoding.PEM))
    record = None
    try:
        for auth in order.authorizations:
            if auth.body.status == messages.STATUS_VALID:
                continue
            if auth.body.identifier.value != name or record:
                raise RuntimeError("unexpected ACME authorization")
            ch = next(c for c in auth.body.challenges if isinstance(c.chall, challenges.DNS01))
            response, value = ch.response_and_validation(key)
            if cf("GET", params={"name": challenge_name}):
                raise RuntimeError("challenge TXT record already exists")
            record = cf("POST", json={"type": "TXT", "name": challenge_name, "content": '"' + value + '"',
                                     "ttl": 60, "comment": "STS2 ACME validation"})
            print("[domain] TXT added", flush=True)
            for _ in range(15):
                time.sleep(4)
                answers = requests.get("https://dns.google/resolve",
                                       params={"name": challenge_name, "type": "TXT"}, timeout=10).json().get("Answer", [])
                if any(a["data"].strip('"') == value for a in answers):
                    break
            else:
                raise RuntimeError("DNS propagation timed out")
            ac.answer_challenge(ch, response)
        complete = ac.poll_and_finalize(order, deadline=dt.datetime.now() + dt.timedelta(seconds=140))
        chain = complete.fullchain_pem.encode()
        cert = x509.load_pem_x509_certificate(chain)
        if cert.extensions.get_extension_for_class(x509.SubjectAlternativeName).value.get_values_for_type(x509.DNSName) != [name] or cert.public_key() != leaf.public_key():
            raise RuntimeError("issued certificate failed identity check")
        temp = target.with_suffix(".new")
        temp.write_bytes(chain.rstrip() + b"\n" + pem(leaf))
        temp.replace(target)
        print(f"[domain] Issued {name} valid until {cert.not_valid_after_utc.isoformat()}", flush=True)
    finally:
        if record:
            cf("DELETE", "/" + record["id"])
            print("[domain] TXT removed", flush=True)


def http_get_text(url: str) -> str:
    r = requests.get(url, timeout=20, allow_redirects=True)
    r.raise_for_status()
    return r.text


def fetch_local_ip_bundle(name="*.my.local-ip.co"):
    # Prefer https directly (http://local-ip.co 301-redirects to https).
    cert_text = http_get_text("https://local-ip.co/cert/server.pem")
    key_text = http_get_text("https://local-ip.co/cert/server.key")
    leaf = x509.load_pem_x509_certificate(first_pem_block(cert_text).encode("ascii"))
    pk_m = re.search(r"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----", key_text)
    if not pk_m:
        raise RuntimeError("no private key block from local-ip.co")
    key = ser.load_pem_private_key(pk_m.group(0).encode("ascii"), None)
    if not key_matches_cert(key, leaf):
        raise RuntimeError("local-ip.co private key does not match certificate public key")

    sans = []
    try:
        sans = leaf.extensions.get_extension_for_class(x509.SubjectAlternativeName).value.get_values_for_type(x509.DNSName)
    except x509.ExtensionNotFound:
        pass
    cn = [a.value for a in leaf.subject.get_attributes_for_oid(NameOID.COMMON_NAME)]
    names = sans or cn
    if name not in names:
        raise RuntimeError(f"unexpected local-ip.co certificate names: {names}")
    now = now_utc()
    if not (leaf.not_valid_before_utc <= now < leaf.not_valid_after_utc):
        raise RuntimeError("local-ip.co upstream certificate is not currently valid")

    intermediates = []
    issuer_cert = None
    try:
        chain_text = http_get_text("https://local-ip.co/cert/chain.pem")
        candidates = all_pem_certs(chain_text)
    except Exception:
        candidates = []
    for cand in candidates:
        try:
            verify_cert_signature(leaf, cand)
            issuer_cert = cand
            break
        except Exception:
            continue
    if issuer_cert is None:
        # AIA caIssuers fallback, same contract as SecureOriginCertificates.cs
        try:
            aia = leaf.extensions.get_extension_for_class(x509.AuthorityInformationAccess).value
            urls = [d.access_location.value for d in aia if d.access_method == AuthorityInformationAccessOID.CA_ISSUERS]
        except x509.ExtensionNotFound:
            urls = []
        for url in urls:
            r = requests.get(url, timeout=15)
            if not r.ok:
                continue
            raw = r.content
            try:
                cand = x509.load_der_x509_certificate(raw)
            except ValueError:
                try:
                    cand = x509.load_pem_x509_certificate(first_pem_block(r.text).encode("ascii"))
                except Exception:
                    continue
            try:
                verify_cert_signature(leaf, cand)
                issuer_cert = cand
                break
            except Exception:
                continue
    if issuer_cert is not None:
        intermediates_pem = issuer_cert.public_bytes(ser.Encoding.PEM)
    else:
        intermediates_pem = b""
        print("[local-ip] warning: no matching intermediate found; writing leaf-only chain (browsers can AIA-fetch)", flush=True)

    leaf_pem = first_pem_block(cert_text).encode("ascii") + b"\n"
    key_out = pem(key)
    return leaf, key, leaf_pem, key_out, intermediates_pem, issuer_cert is not None


def renew_local_ip_cache(force: bool, dry_run: bool):
    folder = Path(os.environ.get("COUCHCOOP_SECURE_CERT_CACHE", "").strip() or
                  (Path(os.environ["LOCALAPPDATA"]) / "SlayTheSpire2" / "couch-coop" / "secure-cert"))
    target_leaf = folder / "server.pem"
    target_key = folder / "server.key"
    target_chain = folder / "intermediates.pem"
    print(f"[local-ip] cache folder {folder}", flush=True)
    print("[local-ip] fetching upstream *.my.local-ip.co bundle...", flush=True)
    leaf, key, leaf_pem, key_out, chain_pem, has_chain = fetch_local_ip_bundle()

    need_write = True
    if target_leaf.exists() and target_key.exists() and not force:
        try:
            cached = x509.load_pem_x509_certificate(first_pem_block(target_leaf.read_text()).encode("ascii"))
            now = now_utc()
            cached_ok = cached.not_valid_before_utc <= now < cached.not_valid_after_utc
            same_or_newer = cached.not_valid_after_utc >= leaf.not_valid_after_utc
            if cached_ok and same_or_newer and cached.fingerprint(hashes.SHA256()) == leaf.fingerprint(hashes.SHA256()):
                need_write = False
        except Exception:
            need_write = True

    if not need_write:
        print(f"[local-ip] cache already up to date (valid until {leaf.not_valid_after_utc.isoformat()})", flush=True)
        return
    if dry_run:
        print(f"[local-ip] DRY RUN: verified upstream bundle valid until {leaf.not_valid_after_utc.isoformat()}; "
              f"intermediate={'yes' if has_chain else 'none'}; would write cache (not writing)", flush=True)
        return

    backup = make_backup_dir(folder, "renew")
    for p in (target_leaf, target_key, target_chain):
        if p.exists():
            shutil.copy2(p, backup / p.name)
    atomic_write(target_leaf, leaf_pem)
    atomic_write(target_key, key_out)
    if chain_pem:
        atomic_write(target_chain, chain_pem)
    elif target_chain.exists():
        target_chain.unlink()

    # Read-back verification matching SecureOriginCertificates.TryMaterialise semantics.
    rleaf = x509.load_pem_x509_certificate(target_leaf.read_bytes())
    rkey = ser.load_pem_private_key(target_key.read_bytes(), None)
    if not key_matches_cert(rkey, rleaf) or not (rleaf.not_valid_before_utc <= now_utc() < rleaf.not_valid_after_utc):
        raise RuntimeError("written local-ip cache failed read-back verification")
    print(f"[local-ip] refreshed cache: valid until {rleaf.not_valid_after_utc.isoformat()} "
          f"(backup in {backup.name}; takes effect on next game/mod start)", flush=True)


def build_direct_ip_leaf(ca_key, ca_cert, ip_list, force_now=False):
    now = now_utc()
    leaf_key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    expiry = now + dt.timedelta(days=90)
    root_expiry = ca_cert.not_valid_after_utc
    if expiry > root_expiry:
        expiry = root_expiry
    san = x509.SubjectAlternativeName([x509.IPAddress(ip) for ip in ip_list])
    cert = (x509.CertificateBuilder()
            .subject_name(x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, "CouchCoop Direct IP")]))
            .issuer_name(ca_cert.subject)
            .public_key(leaf_key.public_key())
            .serial_number(x509.random_serial_number())
            .not_valid_before(now - dt.timedelta(minutes=5))
            .not_valid_after(expiry)
            .add_extension(x509.BasicConstraints(ca=False, path_length=None), critical=True)
            .add_extension(x509.KeyUsage(digital_signature=True, content_commitment=False, key_encipherment=True,
                                         data_encipherment=False, key_agreement=False, key_cert_sign=False,
                                         crl_sign=False, encipher_only=False, decipher_only=False), critical=True)
            .add_extension(x509.ExtendedKeyUsage([ExtendedKeyUsageOID.SERVER_AUTH]), critical=False)
            .add_extension(san, critical=False)
            .add_extension(x509.SubjectKeyIdentifier.from_public_key(leaf_key.public_key()), critical=False)
            .sign(ca_key, hashes.SHA256()))
    if not key_matches_cert(leaf_key, cert):
        raise RuntimeError("generated Direct-IP key mismatch")
    verify_cert_signature(cert, ca_cert)
    p12 = pkcs12.serialize_key_and_certificates(name=b"leaf", key=leaf_key, cert=cert, cas=None,
                                                encryption_algorithm=ser.NoEncryption())
    return p12, cert


def load_direct_ip_ca(doc):
    if doc.get("Version") != 1:
        raise RuntimeError("unsupported identity.json Version")
    ca_p12 = base64.b64decode(doc["Authority"])
    ca_key, ca_cert, _ = pkcs12.load_key_and_certificates(ca_p12, None)
    if ca_key is None or ca_cert is None or not key_matches_cert(ca_key, ca_cert):
        raise RuntimeError("Direct-IP authority PKCS12 missing or mismatched key")
    now = now_utc()
    if not (ca_cert.not_valid_before_utc <= now < ca_cert.not_valid_after_utc):
        raise RuntimeError("Direct-IP authority certificate expired")
    return ca_key, ca_cert


def renew_direct_ip_leaf(force: bool, dry_run: bool):
    root = Path(os.environ["LOCALAPPDATA"]) / "SlayTheSpire2" / "couch-coop" / "direct-ip-identity"
    path = root / "identity.json"
    print(f"[direct-ip] identity {path}", flush=True)
    if not path.exists():
        print("[direct-ip] identity.json not created yet - skip (Mod creates it on first Direct-IP setup)", flush=True)
        return
    doc = json.loads(path.read_text(encoding="utf-8"))
    ca_key, ca_cert = load_direct_ip_ca(doc)
    leaf_p12 = base64.b64decode(doc["Leaf"])
    _, cur_leaf, _ = pkcs12.load_key_and_certificates(leaf_p12, None)
    if cur_leaf is None:
        raise RuntimeError("current Direct-IP leaf missing")
    ip_list = cur_leaf.extensions.get_extension_for_class(x509.SubjectAlternativeName).value.get_values_for_type(x509.IPAddress)
    if not ip_list:
        raise RuntimeError("current Direct-IP leaf has no IP SANs")

    now = now_utc()
    if not force and cur_leaf.not_valid_after_utc > now + dt.timedelta(days=30):
        print(f"[direct-ip] leaf valid until {cur_leaf.not_valid_after_utc.isoformat()} (>30 days left) - skip (covered on future runs)", flush=True)
        return

    # Always exercise the builder + verification first (even in dry-run).
    new_p12, new_cert = build_direct_ip_leaf(ca_key, ca_cert, ip_list)
    check_key, check_cert, _ = pkcs12.load_key_and_certificates(new_p12, None)
    if check_key is None or not key_matches_cert(check_key, new_cert) or check_cert.serial_number != new_cert.serial_number:
        raise RuntimeError("PKCS12 round-trip verification failed")
    print(f"[direct-ip] new leaf built & verified under unchanged CA (SANs={[str(i) for i in ip_list]}), "
          f"valid until {new_cert.not_valid_after_utc.isoformat()}", flush=True)
    if dry_run:
        print("[direct-ip] DRY RUN: not writing identity.json", flush=True)
        return

    backup = make_backup_dir(root, "renew")
    shutil.copy2(path, backup / "identity.json")
    out_doc = {"Version": 1, "Authority": doc["Authority"],
               "Leaf": base64.b64encode(new_p12).decode("ascii")}
    atomic_write(path, json.dumps(out_doc, separators=(",", ":")).encode("utf-8"))

    verify_doc = json.loads(path.read_text(encoding="utf-8"))
    _, verify_ca = load_direct_ip_ca(verify_doc)
    vk, vc, _ = pkcs12.load_key_and_certificates(base64.b64decode(verify_doc["Leaf"]), None)
    if verify_ca.subject != ca_cert.subject or not key_matches_cert(vk, vc) or vc.serial_number != new_cert.serial_number:
        raise RuntimeError("identity.json read-back verification failed")
    print(f"[direct-ip] identity.json leaf renewed (backup in {backup.name}; CA unchanged so trusted roots on phones remain valid)", flush=True)


def main():
    parser = argparse.ArgumentParser(description="Renew domain, local-ip.co secure cache, and Direct-IP leaf certificates.")
    parser.add_argument("legacy_key_file", nargs="?", default=None, help=argparse.SUPPRESS)
    parser.add_argument("--key-file", default=None, help="Path to file containing the Cloudflare cfut_ API token")
    parser.add_argument("--domain", default=DOMAIN_DEFAULT, help="Domain to renew with Let's Encrypt DNS-01")
    parser.add_argument("--force", action="store_true", help="Ignore 30-day renewal windows for domain and Direct-IP")
    parser.add_argument("--force-direct-ip", action="store_true", help="Renew Direct-IP leaf even outside 30-day window")
    parser.add_argument("--dry-run", action="store_true", help="Validate and test-build everything without writing production files")
    args = parser.parse_args()

    key_file = args.key_file or args.legacy_key_file
    failures = []
    steps = [
        ("domain", lambda: renew_domain(key_file, args.domain, args.force, args.dry_run)),
        ("local-ip-cache", lambda: renew_local_ip_cache(args.force, args.dry_run)),
        ("direct-ip-leaf", lambda: renew_direct_ip_leaf(args.force or args.force_direct_ip, args.dry_run)),
    ]
    for label, fn in steps:
        print(f"=== step {label} ===", flush=True)
        try:
            fn()
        except Exception as e:
            traceback.print_exc()
            failures.append((label, str(e)))

    print("=== summary ===", flush=True)
    if failures:
        for label, msg in failures:
            print(f"FAILED: {label}: {msg}", flush=True)
        sys.exit(1)
    print("All certificate steps completed without errors.", flush=True)


if __name__ == "__main__":
    main()
