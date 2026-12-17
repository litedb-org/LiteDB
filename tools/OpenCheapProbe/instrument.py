import re,sys,os,glob
root=sys.argv[1]
targets={
 'LiteDB/Client/Database/LiteDatabase.cs':['LiteDatabase','Dispose'],
 'LiteDB/Client/Structures/ConnectionString.cs':['CreateEngine'],
 'LiteDB/Engine/LiteEngine.cs':['LiteEngine','Open','OpenWithReadOnlyFallback','CloseOwned','Close','Dispose','CopyHostServices','ValidateCollationStamp','MigrateIndexOrdering'],
 'LiteDB/Client/Direct/DirectProcessHost.cs':['Attach','DirectProcessHost','Release','OpenAdmission'],
 'LiteDB/Client/Shared/NativeAdmission.cs':['Normalize','Open','EnterPath','Dispose','AliasHasSeparateLog'],
 'LiteDB/Client/Shared/SharedParticipantRegistry.cs':['ReleaseIdle','ReleaseIdleBeforeExclusive','Attach'],
 'LiteDB/Client/Shared/DatabaseFileIdentity.cs':['CanonicalPath','Open','Identity','RequireLocalVolume','ChangeTime'],
 'LiteDB/Client/Shared/DatabaseVolumePolicy.cs':['IsNative','RequireDatabaseMount'],
 'LiteDB/Client/Shared/DatabaseFileLock.cs':['DatabaseFileLock','Admit','Dispose','Lock','Conflicts','Unlock'],
 'LiteDB/Client/Shared/DatabaseMountIdentity.cs':['IsFileMount'],
 'LiteDB/Client/Shared/DatabasePathLock.cs':['Claim'],
 'LiteDB/Engine/Services/RebuildRecovery.cs':['EnsureAvailable'],
 'LiteDB/Engine/Disk/DiskService.cs':['DiskService','ValidateExistingData','TakeOpeningHeader','GetFileLength'],
 'LiteDB/Engine/Disk/DiskService.Validation.cs':['ValidateExistingData'],
 'LiteDB/Engine/Disk/DiskService.Dispose.cs':['Dispose'],
 'LiteDB/Engine/Disk/DiskService.TrailingPages.cs':['TrimTrailingPages'],
 'LiteDB/Engine/Disk/MemoryCache.cs':['MemoryCache','Dispose'],
 'LiteDB/Engine/Services/WalIndexService.cs':['WalIndexService','RestoreIndex','TryCloseCheckpoint'],
 'LiteDB/Engine/Services/TransactionMonitor.cs':['TransactionMonitor','Dispose','CloseOwner','DisposeOwner'],
 'LiteDB/Engine/EngineState.cs':['EngineState','RunClose'],
 'LiteDB/Engine/Sort/SortDisk.cs':['SortDisk','Dispose'],
 'LiteDB/Client/Shared/SharedEngine.cs':['SharedEngine','OpenAdmission','TryOpenSnapshot','CreateEngine','Dispose','Query','CloseEngine'],
 'LiteDB/Client/Shared/SharedConnectionLease.cs':['Open','Dispose'],
 'LiteDB/Client/Shared/SharedMemoryAuthority.cs':['Open','SharedMemoryAuthority','Dispose'],
 'LiteDB/Client/Shared/SharedMemoryReaderTable.cs':['Open','Dispose','Release'],
 'LiteDB/Client/Shared/SharedMemoryFinalClose.cs':['Run'],
 'LiteDB/Client/Shared/SharedRangeLocks.cs':['SharedRangeLocks','Dispose'],
 'LiteDB/Engine/Disk/StreamFactory/FileStreamFactory.cs':['GetStream','GetLength','Exists'],
 'LiteDB/Engine/Engine/SystemCollections.cs':['GetCollectionNames'],
}
mods=r'(?:(?:public|internal|private|protected|static|override|virtual|sealed|unsafe|new|extern|readonly)\s+)+'
count=0
for rel,names in targets.items():
    p=os.path.join(root,rel)
    if not os.path.exists(p): print('missing',rel); continue
    s=open(p).read()
    cls=os.path.basename(rel).split('.')[0]
    for name in names:
        rx=re.compile(r'^[ \t]*'+mods+r'(?:[\w<>\[\],\.\? ]+\s+)?'+name+r'\s*(?:<[^>]*>)?\s*\(',re.M)
        out=[];pos=0
        for m in rx.finditer(s):
            # find matching paren end
            i=m.end()-1;depth=0
            while True:
                c=s[i]
                if c=='(':depth+=1
                elif c==')':
                    depth-=1
                    if depth==0:break
                i+=1
            j=i+1
            t=j
            while t<len(s) and s[t] in ' \t\r\n': t+=1
            if s[t]==':':
                t=s.index('(',t); d=0
                while True:
                    if s[t]=='(': d+=1
                    elif s[t]==')':
                        d-=1
                        if d==0: break
                    t+=1
                j=t+1
            # scan to first { or ; or =>
            k=j
            while k<len(s) and s[k] not in '{;=':k+=1
            if k>=len(s) or s[k]!='{': continue
            if s[k]=='=' : continue
            line=s.count('\n',0,m.start())+1
            ins=f'\n            using var __op = global::LiteDB.OpenProf.S("{cls}.{name}:{line}");'
            out.append((k+1,ins))
        for k,ins in reversed(out):
            s=s[:k]+ins+s[k:]; count+=1
    open(p,'w').write(s)
print('instrumented',count)
