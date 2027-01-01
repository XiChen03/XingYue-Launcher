Imports System.IO

''' <summary>
''' 社区资源的一键安装：识别本地已安装版本、解析必需前置并自动补齐。
''' 目前支持 Mod、资源包与光影包。
''' </summary>
Public Class ModInstaller

    ''' <summary>本地资源文件夹中的一个文件。</summary>
    Public Class LocalFile
        Public Property FullName As String
        Public Property Name As String
        ''' <summary>去掉 .disabled / .old 后缀后的文件名。</summary>
        Public Property EnabledName As String
        Public Property IsDisabled As Boolean
        Public Property Sha1 As String
        Public Property Md5 As String
    End Class

    ''' <summary>一项待安装的资源（主资源或前置）。</summary>
    Public Class Target
        Public Property ProjectId As String
        Public Property Platform As ResourcePlatforms
        Public Property Version As ResourceVersion
    End Class

    ''' <summary>根据工程类型决定可以安装到哪类目录；不支持一键安装时返回 0。</summary>
    Public Shared Function GetResourceType(Project As ResourceProject) As ResourceTypes
        If Project Is Nothing Then Return 0
        If Project.Types.HasFlagF(ResourceTypes.Mod) Then Return ResourceTypes.Mod
        If Project.Types.HasFlagF(ResourceTypes.ResourcePack) Then Return ResourceTypes.ResourcePack
        If Project.Types.HasFlagF(ResourceTypes.Shader) Then Return ResourceTypes.Shader
        Return 0
    End Function

    ''' <summary>资源类型对应的版本独立子目录。不支持时返回 Nothing。</summary>
    Public Shared Function GetSubFolder(Type As ResourceTypes) As String
        Select Case Type
            Case ResourceTypes.Mod : Return "mods\"
            Case ResourceTypes.ResourcePack : Return "resourcepacks\"
            Case ResourceTypes.Shader : Return "shaderpacks\"
            Case Else : Return Nothing
        End Select
    End Function

    ''' <summary>获取版本对应的安装目录并确保其存在。</summary>
    Public Shared Function GetTargetFolder(Instance As McInstance, Type As ResourceTypes) As String
        Dim SubFolder As String = GetSubFolder(Type)
        If SubFolder Is Nothing OrElse Instance Is Nothing Then Return Nothing
        If Not Instance.IsLoaded Then Instance.Load()
        Dim Folder As String = Instance.PathIndie & SubFolder
        DirectoryUtils.Create(Folder)
        Return Folder
    End Function

    ''' <summary>扫描资源文件夹下的文件并计算用于比对的哈希。</summary>
    Public Shared Function ScanLocalFiles(Folder As String, Type As ResourceTypes) As List(Of LocalFile)
        Dim Result As New List(Of LocalFile)
        If Folder Is Nothing OrElse Type = 0 OrElse Not DirectoryUtils.Exists(Folder) Then Return Result
        Dim Allowed As String() = If(Type = ResourceTypes.Mod, {".jar", ".litemod", ".zip"}, {".zip"})
        For Each FullName As String In DirectoryUtils.EnumerateFiles(Folder, False)
            Try
                Dim RawName As String = IO.Path.GetFileName(FullName)
                Dim EnabledName As String = RawName
                Dim LowerName As String = RawName.ToLowerInvariant()
                Dim IsDisabled As Boolean = False
                If LowerName.EndsWith(".disabled") OrElse LowerName.EndsWith(".old") Then
                    IsDisabled = LowerName.EndsWith(".disabled")
                    EnabledName = PathUtils.GetFileNameWithoutExtension(RawName)
                End If
                Dim Ext As String = "." & PathUtils.GetExtension(EnabledName).ToLowerInvariant()
                If Not Allowed.Contains(Ext) Then Continue For
                Result.Add(New LocalFile With {
                    .FullName = FullName,
                    .Name = RawName,
                    .EnabledName = EnabledName,
                    .IsDisabled = IsDisabled,
                    .Sha1 = CryptographyUtils.ComputeFileHash(FullName, CryptographyUtils.HashMethod.Sha1),
                    .Md5 = CryptographyUtils.ComputeFileHash(FullName, CryptographyUtils.HashMethod.Md5)
                })
            Catch ex As Exception
                Logger.Warn(ex, $"读取本地资源文件失败：{FullName}")
            End Try
        Next
        Return Result
    End Function

    ''' <summary>在版本列表中查找本地已安装的那一版，找不到返回 Nothing。</summary>
    Public Shared Function FindInstalledVersion(Versions As IEnumerable(Of ResourceVersion), LocalFiles As List(Of LocalFile), ByRef InstalledFile As LocalFile) As ResourceVersion
        InstalledFile = Nothing
        If Versions Is Nothing OrElse LocalFiles Is Nothing OrElse Not LocalFiles.Any Then Return Nothing
        Dim HashMap As New Dictionary(Of String, LocalFile)(StringComparer.OrdinalIgnoreCase)
        For Each F As LocalFile In LocalFiles
            If Not String.IsNullOrEmpty(F.Sha1) Then HashMap(F.Sha1) = F
            If Not String.IsNullOrEmpty(F.Md5) Then HashMap(F.Md5) = F
        Next
        For Each Version As ResourceVersion In Versions
            If String.IsNullOrEmpty(Version.Hash) Then Continue For
            Dim F As LocalFile = Nothing
            If HashMap.TryGetValue(Version.Hash, F) Then
                InstalledFile = F
                Return Version
            End If
        Next
        Return Nothing
    End Function

    ''' <summary>本地文件是否就是指定的资源版本。</summary>
    Public Shared Function IsSameVersion(Version As ResourceVersion, LocalFile As LocalFile) As Boolean
        If Version Is Nothing OrElse LocalFile Is Nothing OrElse String.IsNullOrEmpty(Version.Hash) Then Return False
        Return Version.Hash.Equals(LocalFile.Sha1, StringComparison.OrdinalIgnoreCase) OrElse
               Version.Hash.Equals(LocalFile.Md5, StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>该版本是否可以安装到指定的游戏版本中。</summary>
    Public Shared Function IsCompatible(Version As ResourceVersion, Instance As McInstance) As Boolean
        If Version Is Nothing OrElse Instance Is Nothing OrElse Not Version.DownloadAvailable Then Return False
        If Version.ResourceType = ResourceTypes.Mod Then
            If Version.GameVersions Is Nothing OrElse Not Version.GameVersions.Any(Function(v) v = Instance.Version.VanillaName) Then Return False
            If Version.ModLoaders <> ModLoaders.None AndAlso
               Not Version.ModLoaders.Flags.Intersect(Instance.Version.ModLoaders.Flags).Any() Then Return False
        End If
        Return True
    End Function

    ''' <summary>从候选版本中选出适用于指定实例的最新版本。</summary>
    Public Shared Function PickBestVersion(Versions As IEnumerable(Of ResourceVersion), Instance As McInstance, Optional Type As ResourceTypes = 0) As ResourceVersion
        If Versions Is Nothing Then Return Nothing
        Dim Candidates = Versions.Where(Function(v) (Type = 0 OrElse v.ResourceType = Type) AndAlso IsCompatible(v, Instance)).ToList()
        If Not Candidates.Any Then Return Nothing
        Return Candidates.
            OrderByDescending(Function(v) v.ReleaseType = ResourceVersion.ReleaseTypes.Release).
            ThenByDescending(Function(v) v.ReleaseDate).First()
    End Function

    ''' <summary>
    ''' 递归解析该版本缺少的必需前置，返回还需要下载安装的前置列表。
    ''' 已经安装在本地的前置会被跳过。
    ''' </summary>
    Public Shared Function ResolveDependencies(Project As ResourceProject, Version As ResourceVersion, Instance As McInstance, LocalFiles As List(Of LocalFile)) As List(Of Target)
        Dim Result As New List(Of Target)
        If Project Is Nothing OrElse Version Is Nothing Then Return Result
        Dim Queue As New Queue(Of String)
        Dim Visited As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {Project.Id}
        If Version.Dependencies IsNot Nothing Then
            For Each Dep As String In Version.Dependencies
                If Not String.IsNullOrEmpty(Dep) Then Queue.Enqueue(Dep)
            Next
        End If
        While Queue.Count > 0
            Dim DepId As String = Queue.Dequeue()
            If Not Visited.Add(DepId) Then Continue While
            Try
                Dim DepVersions = ResourceVersion.FromProjectId(DepId, Project.Platform)
                Dim InstalledFile As LocalFile = Nothing
                If FindInstalledVersion(DepVersions, LocalFiles, InstalledFile) IsNot Nothing Then
                    Logger.Info($"前置 {DepId} 已安装，跳过")
                    Continue While
                End If
                Dim Best = PickBestVersion(DepVersions, Instance, ResourceTypes.Mod)
                If Best Is Nothing Then
                    Logger.Warn($"未找到前置 {DepId} 的兼容版本（{Instance.Version.VanillaName} / {Instance.Version.ModLoaders}）")
                    Continue While
                End If
                Result.Add(New Target With {.ProjectId = DepId, .Platform = Project.Platform, .Version = Best})
                If Best.Dependencies IsNot Nothing Then
                    For Each NextDep As String In Best.Dependencies
                        If Not String.IsNullOrEmpty(NextDep) Then Queue.Enqueue(NextDep)
                    Next
                End If
            Catch ex As Exception
                Logger.Warn(ex, $"获取前置 {DepId} 失败")
            End Try
        End While
        Return Result
    End Function

    ''' <summary>下载并安装资源，以及解析好的前置。下载到临时目录后再替换旧文件。</summary>
    Public Shared Sub StartInstall(Instance As McInstance, Project As ResourceProject, Version As ResourceVersion,
                                   Dependencies As List(Of Target), Optional OnFinished As Action = Nothing)
        Dim Type As ResourceTypes = Version.ResourceType
        Dim Folder As String = GetTargetFolder(Instance, Type)
        If Folder Is Nothing Then Throw New Exception("该资源类型暂不支持一键安装")
        Dim Targets As New List(Of Target)
        Targets.Add(New Target With {.ProjectId = Project.Id, .Platform = Project.Platform, .Version = Version})
        If Dependencies IsNot Nothing Then Targets.AddRange(Dependencies)

        Dim LocalFiles As List(Of LocalFile) = ScanLocalFiles(Folder, Type)
        Dim TempFolder As String = PathTemp & "ResourceInstall\" & Project.Id & "\"
        DirectoryUtils.Create(TempFolder)

        Dim NetFiles As New List(Of NetFile)
        Dim Copies As New List(Of (Temp As String, Final As String))
        Dim OldFiles As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        For Each T As Target In Targets
            Dim AllVersions = ResourceVersion.FromProjectId(T.ProjectId, T.Platform)
            Dim Hashes As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            For Each V As ResourceVersion In AllVersions
                If Not String.IsNullOrEmpty(V.Hash) Then Hashes.Add(V.Hash)
            Next
            For Each F As LocalFile In LocalFiles
                If (Not String.IsNullOrEmpty(F.Sha1) AndAlso Hashes.Contains(F.Sha1)) OrElse
                   (Not String.IsNullOrEmpty(F.Md5) AndAlso Hashes.Contains(F.Md5)) Then OldFiles.Add(F.FullName)
            Next
            Dim FileName As String = T.Version.FileName
            If T.Version.ResourceType = ResourceTypes.Mod Then FileName = FileName.Replace("~", "-")
            Dim TempPath As String = PathTemp & "ResourceInstall\" & Project.Id & "\" & T.ProjectId & "_" & FileName
            Dim FinalPath As String = Folder & FileName
            Dim IsMain As Boolean = T.Version Is Version
            NetFiles.Add(T.Version.ToNetFile(TempPath,
                If(IsMain, ResourceVersion.DownloadReason.Standalone, ResourceVersion.DownloadReason.Dependency),
                Instance.Version.VanillaName, Instance.Version.ModLoaders))
            Copies.Add((TempPath, FinalPath))
        Next

        Dim Loaders As New List(Of LoaderBase)
        Loaders.Add(New LoaderDownload("下载资源文件", NetFiles) With {.ProgressWeight = 3 + Targets.Count, .Block = True})
        Loaders.Add(New LoaderTask(Of Integer, Integer)("安装资源文件",
        Sub()
            For Each OldFile As String In OldFiles
                If Not FileUtils.Exists(OldFile) Then Continue For
                Try
                    FileUtils.Delete(OldFile, True)
                Catch ex As Exception
                    Logger.Warn(ex, $"删除旧版本文件失败：{OldFile}")
                End Try
            Next
            For Each Copy As (Temp As String, Final As String) In Copies
                Try
                    Dim FinalFolder As String = PathUtils.RemoveLastPart(Copy.Final)
                    If Not DirectoryUtils.Exists(FinalFolder) Then Continue For
                    If FileUtils.Exists(Copy.Final) Then FileUtils.Delete(Copy.Final, True)
                    FileUtils.Move(Copy.Temp, Copy.Final)
                Catch ex As Exception
                    Logger.Warn(ex, $"安装文件失败：{Copy.Final}")
                    Throw
                End Try
            Next
        End Sub) With {.ProgressWeight = 1})

        Dim Title As String = If(Type = ResourceTypes.Mod, "安装 Mod", "安装资源")
        Dim Loader As New LoaderCombo(Of Integer)(Title & "：" & Project.TranslatedName, Loaders)
        Loader.OnStateChanged =
        Sub()
            Select Case Loader.State
                Case LoadState.Finished
                    Hint($"已安装 {Project.TranslatedName}！", HintType.Green)
                    If OnFinished IsNot Nothing Then RunInUi(OnFinished)
                Case LoadState.Failed
                    Hint(Title & "失败：" & Loader.Error.GetDisplay(False), HintType.Red)
                Case LoadState.Canceled
                    Hint(Title & "已取消！", HintType.Blue)
                Case Else
                    Return
            End Select
            RunInNewThread(Sub()
                               Try
                                   DirectoryUtils.Delete(TempFolder, True)
                               Catch ex As Exception
                                   Logger.Warn(ex, "清理临时安装目录失败")
                               End Try
                           End Sub, "Clean Resource Install Cache", ThreadPriority.BelowNormal)
        End Sub
        Logger.Info($"开始安装资源 {Project.TranslatedName}：{Version.FileName}（另含 {Targets.Count - 1} 个前置）")
        Loader.Start(1)
        LoaderTaskbarAdd(Loader)
        FrmMain.BtnExtraDownload.ShowRefresh()
        FrmMain.BtnExtraDownload.Ribble()
    End Sub

End Class
