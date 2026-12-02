# KubeLogViewer

> 100% AI generated

A lightweight Kubernetes log viewer for Windows, built as a companion to [OpenLens](https://github.com/MuhammedKalkan/OpenLens).

<img style="width: 600px;" src="KLogScope.Docs/klogscope_screenshot.png">

## Installation

Download the latest release from the [Releases](https://github.com/DanielMigchels/KLogScope/releases) page.

## Requirements

- Windows 10 / 11 (x64)
- [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (or use the self-contained release build)
- Access to a Kubernetes cluster (via kubeconfig)

The **Deployments & Services** workspace lists deployments across namespaces and lets you request a rolling restart. Its **LoadBalancer Services** view shows each service's external address and service-port-to-target-port mapping, including NodePorts. Clusters using MetalLB typically show their assigned address in this list; an address displays as **Pending** until one is assigned.

Deployment restarts and the pod shell use the Kubernetes API directly. They require permission to read and patch deployments and to create pod exec connections, respectively. The shell uses line-oriented input rather than a full terminal.

The **Cluster Dashboard** uses the Kubernetes API directly. Node CPU and memory usage requires metrics-server and permissions to read node metrics and nodes. Drain marks the node unschedulable and evicts pods using the eviction API, respecting disruption budgets; it ignores DaemonSet and mirror pods but includes unmanaged pods and pods with emptyDir data. An unsuccessful drain can leave the node cordoned or partially drained.

## Settings

Settings are stored in `%APPDATA%\KubeLogViewer\settings.json`. Delete the file to reset to defaults.
Use **Manage kubeconfigs** to search, view, rename, remove or restore individual clusters. The details show the API server address configured for each context. Adding a file or importing OpenLens creates a local snapshot under `%APPDATA%\KubeLogViewer\kubeconfigs`; existing registered files are imported on startup. The original kubeconfig is not used afterward and changes to it are not synced. Use **Replace file** to import an updated copy. Relative certificate, key, token-file and executable paths are resolved against the original file's directory; referenced files and credential plugins may still be needed. For pasted text, relative paths are resolved against the local snapshot directory.

Snapshots can contain credentials. Removing a cluster hides its context in KLogScope and can be undone; removing a whole kubeconfig unregisters it but leaves both the original and the local snapshot files on disk.

## Dependencies

- [KubernetesClient](https://github.com/kubernetes-client/csharp) 19.0.2 — official C# Kubernetes client
- .NET 10 WPF
