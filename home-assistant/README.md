# TrustTunnel Manager — Home Assistant integration

Custom integration for monitoring and restarting the TrustTunnel Client service on one or more TrustTunnel Manager nodes. Integration version: 1.2.2.

The integration uses Home Assistant config entries and the Manager's HTTPS monitoring/management API. Runtime compatibility must be verified against the Home Assistant version deployed in your environment; the repository CI checks Python syntax and integration metadata but does not emulate a running Home Assistant instance.

## Features

Each configured Manager becomes one HA device with:

- Manager API connectivity;
- TrustTunnel Client running state;
- embedded VPN watchdog health;
- service state, PID, memory and CPU time;
- RX/TX counters for the configured VPN interface;
- watchdog state, consecutive failures, last check and restart details;
- optional **Перезапустить TrustTunnel Client** button.

The integration polls status every 30 seconds. The restart button is created only when a separate management token is configured for that entry. Existing entries can be configured without deleting them: open the integration's **Configure** dialog and set the optional restart control token. The entry reloads and creates the button.

## Security model

Two independent tokens can be configured on each Manager:

- `Monitoring__ApiToken` — read-only `GET /api/v1/monitoring/status`;
- `Management__ApiToken` — only `POST /api/v1/management/restart`.

The management route has no action argument and always restarts the Manager's configured TrustTunnel Client unit. It does not expose start, stop, configuration editing or arbitrary shell commands. Manager also rate-limits restart requests.

The integration verifies the Manager's TLS certificate against its SHA-256 fingerprint using `aiohttp.Fingerprint`. TLS verification is not disabled. Do not reuse Manager private keys in Home Assistant.

## Configure the Manager API

On each Manager node, add the API tokens to `/etc/trusttunnelmanager/manager.env`:

```dotenv
Monitoring__ApiToken=<64-character-random-token>
Management__ApiToken=<different-64-character-random-token>
```

Generate each token independently with `openssl rand -hex 32`. Keep the values private and do not commit them to source control. The management token is optional: omit `Management__ApiToken` to expose read-only monitoring without a restart button.

After changing the environment file, restart only the Manager service:

```bash
sudo systemctl restart trusttunnelmanager.service
```

The environment file should remain restricted to root and the Manager service group (normally mode `640`, owner `root:trusttunnelmanager`).

## Installation

1. Copy `custom_components/trusttunnel_manager` into `<HA config>/custom_components/`.
2. Restart Home Assistant.
3. Open **Settings → Devices & services → Add integration** and select **TrustTunnel Manager**.
4. Add each Manager as a separate entry.

For each node enter:

- HTTPS address reachable from Home Assistant, preferably the node's WireGuard address. For the `lnc-807` deployment, use `https://10.66.66.1:5080`. Use the corresponding WireGuard address for other nodes.
- that node's `Monitoring__ApiToken`;
- that node's SHA-256 TLS certificate fingerprint (with or without colons);
- that node's `Management__ApiToken` in the optional restart field. Leave the last field empty to configure read-only monitoring without a restart button.

Home Assistant must have a network route to the Manager's WireGuard address, and the Manager firewall must allow TCP port `5080` from the Home Assistant source network. Do not expose this management API directly to the public Internet.

For the `lnc-807` node, the certificate fingerprint can be displayed on the Manager server with:

```bash
sudo openssl x509 -in /etc/trusttunnelmanager/ca/node-identity.crt -noout -fingerprint -sha256
```

## Configure an existing entry

For each already configured Manager: open **Settings → Devices & services**, open the TrustTunnel Manager integration, choose **Configure**, and enter that server's separate `Management__ApiToken`. Save; the integration reloads and adds its restart button. No need to delete and re-add the integration. The option is stored in the HA config entry (not in the dashboard).

## Lovelace button

After configuring a management token, a button entity named **Перезапустить TrustTunnel Client** is created for that Manager. Open the Manager device and add the button entity to a dashboard using a standard Button card. The button also works from the device's entity list; it is not automatically added to the dashboard.
