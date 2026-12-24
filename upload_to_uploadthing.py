import base64
import json
import os
import glob
import time
import hmac
import hashlib
import math
import uuid
from urllib.parse import quote, urlencode

import requests
from sqids import Sqids
from sqids.constants import DEFAULT_ALPHABET

OUTPUT_DIR = "output"
UPLOADTHING_TOKEN = os.environ["UPLOADTHING_TOKEN"]


def decode_token(token):
    return json.loads(base64.b64decode(token))


def djb2(s):
    h = 5381
    for ch in reversed(s):
        h = (h * 33) ^ ord(ch)
        h &= 0xFFFFFFFF
    h = (h & 0xBFFFFFFF) | ((h >> 1) & 0x40000000)
    if h >= 0x80000000:
        h -= 0x100000000
    return h


def shuffle(input_str, seed):
    chars = list(input_str)
    seed_num = djb2(seed)
    for i in range(len(chars)):
        j = int(math.fmod(math.fmod(seed_num, i + 1) + i, len(chars)))
        chars[i], chars[j] = chars[j], chars[i]
    return "".join(chars)


def generate_file_key(app_id, file_seed):
    alphabet = shuffle(DEFAULT_ALPHABET, app_id)
    sqids = Sqids(alphabet=alphabet, min_length=12)
    encoded_app_id = sqids.encode([abs(djb2(app_id))])
    return encoded_app_id + file_seed


def generate_signed_url(base_url, api_key, app_id, file_name, file_size, file_type="audio/mpeg"):
    expires = int(time.time() * 1000) + 3600 * 1000

    # Match JS: encodeURIComponent(value) then URLSearchParams.append()
    params = [
        ("expires", str(expires)),
        ("x-ut-identifier", quote(app_id, safe="")),
        ("x-ut-file-name", quote(file_name, safe="")),
        ("x-ut-file-size", quote(str(file_size), safe="")),
        ("x-ut-file-type", quote(file_type, safe="")),
        ("x-ut-content-disposition", "inline"),
        ("x-ut-acl", "public-read"),
    ]
    query_string = urlencode(params)
    url = f"{base_url}?{query_string}"

    sig = hmac.new(api_key.encode(), url.encode(), hashlib.sha256).hexdigest()
    url += "&" + urlencode([("signature", f"hmac-sha256={sig}")])
    return url


def upload_file(signed_url, file_path, file_name):
    with open(file_path, "rb") as f:
        resp = requests.put(
            signed_url,
            files={"file": (file_name, f, "audio/mpeg")},
            headers={"Range": "bytes=0-"},
        )
    resp.raise_for_status()
    return resp.json()


def load_existing_mapping():
    mapping_path = os.path.join(OUTPUT_DIR, "uploadthing_urls.json")
    if os.path.exists(mapping_path):
        with open(mapping_path) as f:
            return json.load(f)
    return {}


def main():
    token = decode_token(UPLOADTHING_TOKEN)
    api_key = token["apiKey"]
    app_id = token["appId"]
    region = token["regions"][0]

    url_mapping = load_existing_mapping()
    mp3_files = sorted(glob.glob(os.path.join(OUTPUT_DIR, "*.mp3")))
    new_files = [f for f in mp3_files if os.path.basename(f) not in url_mapping]

    print(f"Found {len(mp3_files)} MP3 files, {len(new_files)} new to upload ({region})")

    failed = []
    for i, mp3_path in enumerate(new_files):
        file_name = os.path.basename(mp3_path)
        file_size = os.path.getsize(mp3_path)
        file_seed = base64.urlsafe_b64encode(uuid.uuid4().bytes).decode().rstrip("=")
        file_key = generate_file_key(app_id, file_seed)
        ingest_url = f"https://{region}.ingest.uploadthing.com/{file_key}"
        signed_url = generate_signed_url(ingest_url, api_key, app_id, file_name, file_size)

        try:
            result = upload_file(signed_url, mp3_path, file_name)
            ufs_url = result.get("ufsUrl") or result.get("url", "")
            url_mapping[file_name] = ufs_url
            print(f"[{i+1}/{len(new_files)}] {file_name} -> {ufs_url}")
        except Exception as e:
            failed.append(file_name)
            print(f"[{i+1}/{len(new_files)}] FAILED {file_name}: {e}")

    mapping_path = os.path.join(OUTPUT_DIR, "uploadthing_urls.json")
    with open(mapping_path, "w") as f:
        json.dump(url_mapping, f, indent=2)
    print(f"\nSaved URL mapping to {mapping_path} ({len(url_mapping)} total)")

    # Update catalog.json mp3Urls to point to UploadThing
    catalog_path = os.path.join(OUTPUT_DIR, "catalog.json")
    if os.path.exists(catalog_path):
        with open(catalog_path) as f:
            catalog = json.load(f)
        updated = 0
        for entry in catalog:
            mp3_name = entry.get("mp3FileName", "")
            if mp3_name in url_mapping and entry.get("mp3Url") != url_mapping[mp3_name]:
                entry["mp3Url"] = url_mapping[mp3_name]
                updated += 1
        with open(catalog_path, "w") as f:
            json.dump(catalog, f, indent=2)
        print(f"Updated {updated} entries in catalog.json")

    # Update feed XML enclosure URLs to point to UploadThing
    feed_path = os.path.join(OUTPUT_DIR, "feed-0001.xml")
    if os.path.exists(feed_path):
        import re
        with open(feed_path) as f:
            feed_content = f.read()
        for mp3_name, new_url in url_mapping.items():
            feed_content = re.sub(
                r'url="[^"]*/' + re.escape(mp3_name) + r'"',
                f'url="{new_url}"',
                feed_content,
            )
        with open(feed_path, "w") as f:
            f.write(feed_content)
        print("Updated feed XML URLs")

    if failed:
        print(f"\n{len(failed)} files failed to upload: {', '.join(failed)}")
        raise SystemExit(1)
    else:
        print(f"\nAll {len(new_files)} new files uploaded successfully!")


if __name__ == "__main__":
    main()
