#!/usr/bin/env bash
set -euo pipefail

git checkout beta
git fetch --no-tags upstream refs/heads/main
git merge --no-edit FETCH_HEAD
git push origin HEAD:refs/heads/beta
