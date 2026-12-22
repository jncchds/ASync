#!/usr/bin/env bash
# The signed .ipa between the run that built it and the tag that uploads it: artifacts of a public repository are public, and
# the .ipa's profile names the account's holder. The key is the secret IOS_ARTIFACT_KEY (any long random text; a new one only
# means that the .ipa files kept so far have to be built again).
#
#   IOS_ARTIFACT_KEY=… scripts/ios-ipa-crypt.sh encrypt <in> <out>    also checks that it decrypts to the same file
#   IOS_ARTIFACT_KEY=… scripts/ios-ipa-crypt.sh decrypt <in> <out>
set -euo pipefail
[[ $# == 3 ]] || { echo "usage: $0 encrypt|decrypt <in> <out>" >&2; exit 2; }
: "${IOS_ARTIFACT_KEY:?set the secret IOS_ARTIFACT_KEY}"
export IOS_ARTIFACT_KEY
cipher=(openssl enc -aes-256-cbc -md sha256 -pbkdf2 -iter 200000 -pass env:IOS_ARTIFACT_KEY)
case "$1" in
  encrypt)
    "${cipher[@]}" -salt -in "$2" -out "$3"
    "${cipher[@]}" -d -in "$3" | cmp - "$2"
    ;;
  decrypt) "${cipher[@]}" -d -in "$2" -out "$3" ;;
  *) echo "usage: $0 encrypt|decrypt <in> <out>" >&2; exit 2 ;;
esac
echo "$1ed: $3 ($(wc -c < "$3" | tr -d ' ') bytes)"
