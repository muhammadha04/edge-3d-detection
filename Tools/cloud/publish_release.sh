#!/bin/bash
# Publishing side (Claude's workspace): joins the staged parts from BuildForCloud.bat, checks the sha256 and publishes
# a GitHub release with the APK + InstallLatest.bat.  usage: publish_release.sh <dir with apk.part* + manifest.json> <commit> [notes file]
set -e
dir=$1; commit=$2; notes=${3:-}
repo=muhammadha04/edge-3d-detection
cat $(ls $dir/apk.part* | sort) > /tmp/QuestDetect3D.apk
want=$(python3 -c "import json,sys;print(json.load(open('$dir/manifest.json',encoding='utf-8-sig'))['sha256'])")
got=$(sha256sum /tmp/QuestDetect3D.apk | cut -d' ' -f1)
[ "$want" = "$got" ] || { echo "sha256 mismatch $want vs $got"; exit 1; }
stamp=$(date -u +%Y%m%d-%H%M)
tag="build-$stamp-${commit:0:7}"
name="QuestDetect3D $stamp (${commit:0:7})"
body=$(printf '%s\n\nBuilt from commit %s. Install on the Quest from a laptop: download InstallLatest.bat from this release and double-click it (USB, developer mode), or open the APK in Meta Quest Developer Hub.\nsha256 %s' "$( [ -n "$notes" ] && cat "$notes" )" "$commit" "$got")
id=$(gh api repos/$repo/releases -f tag_name="$tag" -f target_commitish="$commit" -f name="$name" -f body="$body" -F prerelease=true --jq .id)
up() { gh api -X POST "https://uploads.github.com/repos/$repo/releases/$id/assets?name=$2" -H "Content-Type: $3" --input "$1" --jq .browser_download_url; }
up /tmp/QuestDetect3D.apk "QuestDetect3D-$stamp-${commit:0:7}.apk" application/vnd.android.package-archive
up "$(dirname $0)/InstallLatest.bat" InstallLatest.bat application/octet-stream
echo "release: https://github.com/$repo/releases/tag/$tag"
