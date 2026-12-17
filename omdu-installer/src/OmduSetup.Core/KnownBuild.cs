namespace OmduSetup.Core;

// Facts about the only supported client build. Computed from an untouched Steam install of build 11118.
public static class KnownBuild
{
    public const string Build = "11118";
    // NetworkProtocols.ProtocolVersion.cProtocolVersion of that menu (the server reports it at /omdu/info).
    public const string ProtocolVersion = "2.7.11118.0";

    // SHA-256 of the original Dashboard\Bin\SpitfireDashboard_Data\Managed\Assembly-CSharp.dll (4,204,544 bytes).
    public const string OriginalAssemblySha256 = "a6c0db32a50cd302a69386abca52bb76a9f6e4c5a504afc16e3878541ed40fbf";
    public const long OriginalAssemblySize = 4204544;

    // SHA-256 of the original DashboardConfig.xml (informational: the config is patched by element, not by hash).
    public const string OriginalConfigSha256 = "75b4e18d5206b78ffed979336ac2e178bcbf970aa84e72cf0c6953ffd534f898";

    // The official server's 3072-bit RSA modulus. Stored in Assembly-CSharp.dll (RDBSocket.mPublicKey and an ldstr in
    // RDBSocket) as UTF-16LE inside "<RSAKeyValue><Modulus>...</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>".
    public const string OriginalModulus =
        "v3Sdy0qvlS1SVrHRmo5jLIZtHxkidSznT4x2WO4F/FPWay1fRYpHAHTojFeLCAseZR2ASsQrq2q/vfVfsWEV2hbioUiDXHMihUCcgzrdJ4hXG265W4BFuLWEWGFYwioC+yUO2+8rPY2fq5V+aEBxjW6jPQ1j7/DGjMJxXekuqoQEK2g/rFNvNdBn/v33Ff5Y4CJ18XdnMAxM4TVy0SqnSltAMhmjl3RV1Yl/R2qhMBVEQINaVUbMAZC63a8Uj4+wcylTkcs3T/tJiPvhyACnX9NfUsW2M+XTVoR6JTUadoS1F8wfsTp+auYjGv8iQqLeguxs6hPjoyK4c07oZrAbUHg2cjA4+EU7dHTeKjmbZBnmKU0Z4nw+XIRxDTFkYAhRVXhl73vL7m74PsuL8DvCmyQkyzbaedmqxBz+mT1U0Yef0G9IxKE6sfThY1UYYsvIaaLyxbjUebG/wydWsRNz8GMzOLuvCvQSSWCglUvaUXqjmt83ElekKVM/FJE6fVhd";

    public const string Exponent = "AQAB";
    public const int ModulusOccurrences = 2;
}
