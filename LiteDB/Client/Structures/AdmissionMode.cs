namespace LiteDB
{
    /// <summary>
    /// How a file database is admitted when its storage cannot hold native admission (the OS lock that keeps a
    /// second writer out). See docs/storage-support.md.
    /// </summary>
    public enum AdmissionMode
    {
        /// <summary>
        /// Native admission on every local file system. Network storage (NFS, SMB/CIFS, UNC paths and mapped
        /// drives, macOS network volumes), virtual storage (FUSE, 9p, virtiofs, WSL drvfs) and storage of unknown
        /// locality are refused (connection string <c>Admission=native</c>, the default).
        /// </summary>
        Native = 0,

        /// <summary>
        /// Unsafe: open such storage anyway, without cross-process locking, as LiteDB 5 did. In this process,
        /// Direct connections that use the same path still share one engine, and Direct and Shared connections
        /// still refuse each other. Other processes, hosts or VMs that open the same file are not kept out, and
        /// concurrent writers can corrupt the database. A warning is raised once per file on the
        /// <c>LiteDB.Admission</c> event source. Shared one-file and experimental checkpoint modes stay refused
        /// there (connection string <c>Admission=unsafe-shared-storage</c>).
        /// </summary>
        UnsafeSharedStorage = 1,
    }
}
