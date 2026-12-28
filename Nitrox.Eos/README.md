# Nitrox.Eos

Lets players join a server with an invite code, without port forwarding or a VPN. [Epic Online Services](https://dev.epicgames.com/docs/game-services/p2p) (EOS)
connects both players directly by punching through their NATs, and the normal game traffic is sent through that connection.

The compiled EOS SDK is in the `Sdk` directory. It's proprietary software from Epic Games, so the license of Nitrox doesn't apply to it.
Epic allows distributing it in compiled form only: don't add its source code.

Builds without credentials work normally, but invite codes are unavailable.

## Setup

1. In the [developer portal](https://dev.epicgames.com/portal), open the product settings:
   1. Add a client policy of type **Peer2Peer**. Never use *TrustedServer*: anyone can extract the credentials from a build.
   2. Add a client that uses this policy.
   3. Add a deployment to the **Live** sandbox. Players log in anonymously with a device ID, which Epic refuses on private deployments such as those
      of the *Dev* sandbox (`deployment_user_access_forbidden`).
2. Create `Eos.local.props` in the root of this repository. It's ignored by git; **never commit or share it**.

   ```xml
   <Project>
       <PropertyGroup>
           <EOS_PRODUCT_ID></EOS_PRODUCT_ID>
           <EOS_SANDBOX_ID></EOS_SANDBOX_ID>
           <EOS_DEPLOYMENT_ID></EOS_DEPLOYMENT_ID>
           <EOS_CLIENT_ID></EOS_CLIENT_ID>
           <EOS_CLIENT_SECRET></EOS_CLIENT_SECRET>
       </PropertyGroup>
   </Project>
   ```

   Environment variables with the same names work too, for example from the secrets of a build pipeline.
   Values in the file take priority, even empty ones.
3. Build Nitrox.

## Updating the SDK

Download the EOS C# SDK from the developer portal, extract it outside of this repository and run:

```
dotnet build Nitrox.Eos/Sdk/EosSdk.csproj -c Release -p:EosSdkPath=/path/to/EOS-SDK-CSharp
```

This replaces the files in the `Sdk` directory.

## Usage

- Host: turn on *Enable invite codes (P2P)* in the server settings and start the server. The invite code is shown in the server console.
  `p2p` shows it again, `p2p regenerate` replaces it so that the previous code stops working.
  Join your own server through `127.0.0.1`, as usual.
- Player: add a server and enter the invite code as address. The port isn't used.

On macOS, the server and the game share one login in the keychain. Whichever didn't create it asks for permission the first time: choose *Always Allow*.
Login waits until this is answered.

Some networks, such as mobile networks, don't allow direct connections. `RELAY_CONTROL` in `EosP2PTransport` can be changed to fall back to relays from Epic.
