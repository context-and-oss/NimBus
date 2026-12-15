#!/usr/bin/env bash
# Prepares the Aspire CLI bundle in ~/.aspire before a parallel build.
#
# The AppHosts that set AspireUseCliBundle (e.g. CrmErpDemo.AppHost) each run this same setup
# into ~/.aspire during a parallel build on a runner without the bundle, and one that loses
# the race fails with ASPIRE009. Preparing it once up front avoids that.
#
# Keep ASPIRE_CLI_VERSION in step with the Aspire.Hosting.AppHost package.
#
# Usage: .github/scripts/setup-aspire.sh
set -euo pipefail

ASPIRE_CLI_VERSION=17.0.0

dotnet dnx --yes "aspire.cli@${ASPIRE_CLI_VERSION}" -- setup --install-path "$HOME/.aspire"
