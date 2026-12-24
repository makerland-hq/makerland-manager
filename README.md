<p align="center">
  <img src="docs/icon.svg" width="160" alt="Makerland Manager icon">
</p>

# Makerland Manager

A Hyper-V manager for macOS and Windows, with Proof's provisioning built in. It reaches hosts with PowerShell remoting over SSH, so it needs no agent on them, and it favours data you refresh when you want it over live updates.

It comes in two parts that share one core library:

- **Makerland Manager**, a desktop app built with Avalonia, which is installed as **Manager**. It keeps a warm session to each host and caches what it last saw.
- **`mm`**, a command line modelled on the Azure CLI, for scripts and agents. It is stateless: each command connects, does its work and exits.

## Installing

Each [release](https://github.com/makerland-hq/makerland-manager/releases) has an MSI for Windows (x64) and a package for macOS (Apple silicon), both made for silent, per-machine installs such as Intune's. Each installs the app and `mm` together, self-contained, and puts `mm` on the PATH. Upgrading replaces the previous version, and uninstalling leaves each user's settings.

- **Windows** needs the OpenSSH client and its Authentication Agent service, which Windows ships disabled. Quit the app before upgrading: Windows Installer closes programs that hold its files, and a deployment they are running stops with them.
- **macOS** packages are signed ad hoc rather than with a Developer ID, so Gatekeeper blocks one downloaded in a browser until it's allowed in System Settings.

The app logs to `%LOCALAPPDATA%\Makerland Manager\Logs` or `~/Library/Logs/Makerland Manager`; **Help › Open Logs Folder** opens it.

## Settings

Both read `settings.json`, which the app's Settings window edits: in `~/Library/Application Support/Makerland Manager/` on macOS, `%APPDATA%\Makerland Manager\` on Windows and `~/.config/makerland-manager/` on Linux, or wherever `MM_SETTINGS` points.

```json
{
  "sshUser": "admin",
  "signInCommand": "step ssh login admin@example.com --provisioner sso",
  "hosts": ["hv01.example.com", "hv-edge.example.com"],
  "libraries": [{ "name": "csv-images", "path": "C:\\ClusterStorage\\Volume1\\Images", "readableFrom": "lab-cl01" }],
  "theme": "system"
}
```

`hosts` are reached over SSH by those names. The other nodes of a cluster one of them belongs to are found from the cluster and reached under the same domain, so naming one node per cluster is enough; naming every node saves a round of connections. `sshUser` defaults to your own user name, and `MM_SSH_USER` overrides it. A library's `readableFrom` is the host or cluster that can read its path. Images are the `.vhdx` files in a library's folder or up to three folders below it, so Packer's `<image>\<commit>\` output can be a library as it is; the commit folder is shown as the image's version. `theme` is `dark` (the default), `light` or `system`, and applies to the app only.

`signInCommand` puts a certificate in the SSH agent. The app runs it at launch when the agent holds no keys, or only an expired certificate, and from the SSH status in the toolbar. It runs without a terminal, so it must not prompt: name the provisioner or anything else it would ask for.

## Reading hosts

`mm host list`, `mm cluster list`, `mm vm list`, `mm vm show --name` and `mm image list` read the hosts every time. Output is a table in a terminal and JSON when redirected, or what `-o json|yaml|table|tsv` asks for. A host that doesn't answer is reported on stderr and shown as offline; the rest of the output is still printed. `--query` filters and reshapes the output with a [JMESPath](https://jmespath.org) expression, as in the Azure CLI. `mm account show` says what the SSH agent holds.

On a host, a read runs one script in its own scope of a PowerShell session: the helper functions in `src/MakerlandManager.Core/Hosts/HostBundle.ps1` and a call to one of them. It reads through CIM and leaves nothing behind.

## Changing VMs

The app's VM menu, a VM's context menu and its details, and `mm vm start`, `stop`, `restart`, `delete` and `finish` do the same things. A clustered VM starts through its cluster, on the node the cluster chooses. `stop` asks the guest to shut down, or cuts its power with `--turn-off`.

`delete` needs the VM to be off and removes its clustered role with it. Its disks stay unless `--delete-disks` is given, and then only disks in the VM's own folder go, once every node of the cluster has said that no other VM uses them. A disk elsewhere always stays, as a storage driver may own it.

`finish` records how provisioning went for a guest that couldn't report it, which clears the secrets from the VM's notes.

`mm image import <file> --library <name>`, or **File › Import Image…**, copies a VHDX to a library over SFTP. It takes its name there only once it's whole.

`mm` exits with 0 when it worked, 1 when it failed, 2 for a mistake in the command, 3 when the VM or library doesn't exist, 4 when the user has to sign in, and 130 when canceled. Errors go to stderr, as JSON when it's redirected.

## Deploying a VM

A VM is described by a spec: YAML holding everything but its passwords. The app's New VM form saves one with **Save as vm.yaml**, and **Copy mm command** gives the same VM as an `mm` command. The form opens one with **Open vm.yaml…**. To deploy one from the command line:

```bash
MM_ADMIN_PASSWORD=… mm vm create --spec k8s-w-05.yaml
```

A domain join's password comes from `MM_DOMAIN_PASSWORD`. Without the variables, `mm` asks for the passwords. `--dry-run` prints the notes the VM would get, with secrets left out, then checks the host without changing anything; without settings to find a host by, it stops at the notes.

### Where the VM goes

`target` is a cluster or a host, never both:

```yaml
target:
  cluster: lab-cl01
  affinity:              # optional
    allowed-hosts: [hv01, hv02]
    preferred-hosts: [hv02]
```

```yaml
target:
  host: hv01.example.com
```

On a cluster, the VM is always a clustered role. The host it's built on is an implementation detail: the one with the most free memory, or the only one that can read the image. The cluster chooses where the VM runs when it first starts. On a host, the VM runs there and is never clustered, even if the host is a cluster's node.

`affinity`, **Customize Scheduling Policy** in the app, holds a VM on a cluster to some of its hosts. With `allowed-hosts`, the VM never runs on any other, and stays down while they are; the VM's cluster resources get them as possible owners. `preferred-hosts` lists the hosts to try first, best first, as the role's preferred owners. Both are set before the first start.

`--cluster` or `--host` replaces the spec's whole target, affinity included. `--allowed-host` and `--preferred-host`, each repeatable, replace one list of the affinity. A host given by FQDN is reached without any settings; anything else is found through the hosts in the settings.

### What a deployment does

A deployment checks the host, copies the image to the VM's folder, creates the VM with a static MAC, writes the Proof block into its notes, adds it to the cluster, starts it, and waits for the guest to report that provisioning finished. With `provision: false` the guest isn't set up: the VM starts as its image left it. First-boot setup and identity need Proof's refresher, 0.4.0-beta1 or later, on the hosts. A failed step stops it and leaves what was made in place.

### First-boot setup

The deployment writes the VM's configuration into its Hyper-V notes, between `#proof-metadata-begin` and `#proof-metadata-end`. The [Proof](https://github.com/charlespick/Proof) refresher on the VM's host serves it to the guest, where cloud-init (Linux) or Cloudbase-Init (Windows) reads it as OpenStack metadata. The image must carry the Proof client, 0.3.0-beta1 or later, and a Windows image Cloudbase-Init.

| Setting | Linux | Windows |
| ------- | ----- | ------- |
| Static address | cloud-init applies it, with the search domain | Cloudbase-Init applies it |
| Hostname | Set with the FQDN, which `/etc/hosts` maps to `127.0.1.1` | Up to 15 characters |
| Admin account | A new user with `sudo` and the SSH key. SSH doesn't accept passwords. | The built-in Administrator's password |
| Time zone | The image's | The spec's, or this computer's |
| Domain join | None | `Add-Computer`, then a restart once the guest has reported |
| Init script | bash | A `.ps1`, `.cmd` or `.bat`, stopped after 30 minutes |

The configuration names the network adapter by its MAC address, so every VM gets a static one, which also stays the same on whichever node it runs.

The user data and the Administrator password are marked sensitive, and the refresher removes them from the notes when the guest reports `complete` or `failed`. If a guest never reports, they stay there until someone runs `mm vm finish` or **Finish Provisioning…**.

A VM has one network adapter and IPv4 only. The notes hold at most 32,768 characters, which a large init script can exceed; the deployment then stops before it makes anything. On Windows, the image's built-in administrator must be named `Administrator`.

### Workload identity

A VM with a Proof identity gets a tenant, an assigned ID and optional security tags in its notes. The refresher signs them into the VM's host token, and the issuer puts them in every token it gives the VM, with the subject `tenant:<tenant>:assignedID:<assigned-id>:vmID:<vm-id>` for other services to match.

An identity isn't secret and stays in the notes. Changing it there changes what the VM's tokens say, so **whoever can write a VM's notes decides what the VM can claim to be**. See Proof's [security notes](https://github.com/charlespick/Proof/blob/main/docs/security.md#vm-identity-and-who-sets-it).

## Layout

```
src/
  MakerlandManager.Core/   host connections, queries and deployment; Templates/ holds the first-boot scripts
  MakerlandManager.Cli/    the `mm` command
  MakerlandManager.App/    the desktop app
tests/MakerlandManager.Tests/
installer/                 the Windows installer
packaging/macos/           the macOS app bundle and package
build/                     versions, from git tags, and the licenses to publish
licenses/                  the licenses of what the packages include
```

## Building

The core library reads and writes Proof blocks with [`Proof.Notes`](https://www.nuget.org/packages/Proof.Notes) from nuget.org.

```bash
dotnet test --solution MakerlandManager.slnx
```

Packages are built on their own system, by `dotnet build installer/MakerlandManager.Installer.wixproj -c Release` on Windows and `packaging/macos/build-pkg.sh <folder>` on macOS. The macOS 26 icon needs Xcode 26; without it the package falls back to the older icon. CI builds, installs and tests both on every push.

## Releasing

Push a tag such as `v1.2.0`, or `v1.3.0-rc.1` for a prerelease, on a commit on `main`. CI publishes both packages and their checksums as a GitHub release. Every version number comes from the tag: see [`build/Version.targets`](build/Version.targets).

## License

[Apache License 2.0](LICENSE). The packages include other projects' work under [their own licenses](licenses/README.md).
