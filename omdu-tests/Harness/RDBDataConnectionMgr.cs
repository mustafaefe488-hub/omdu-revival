// ADAPTED COPY of the decompiled client's RDBDataConnectionMgr.cs (Unity bits replaced, logic kept).
// Changes are marked with  // [test-harness].
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Assets.Scripts.DBInterface.Services;
using NetworkProtocols;
using UnityEngine;

public class RDBDataConnectionMgr // [test-harness] was MonoBehaviour
{
	public delegate void DOnMessageReceived(BotNetMessage msg);

	public delegate void DOnConnectionChanged(RDBSocket.Status status);

	public delegate void DOnRegistrationResult(eAuthRegisterUserStatus result);

	public delegate void DOnVersionMismatch(eClientHandshakeOutcome result, string reason);

	protected const float cDashboardConnectProgressTimeout = 5f;

	protected const uint cDashboardConnectAutoRetryCount = 4u;

	protected const int cMaxPacketsPerUpdate = 15;

	protected const float cServerPingTimer = 3f;

	private const string cDataMapFileName = "Resources\\DataMap.xml";

	private const string cCardDatabaseFileName = "Resources\\CardDatabase.xml";

	private const string cLevelUnlocksDatabaseFileName = "Resources\\LevelUnlocks.xml";

	private const string cCBTemplateDefinitionsFileName = "Resources\\CBTemplateDefinitions.xml";

	private const string cCraftRecipesFileName = "Resources\\CraftRecipes.xml";

	private const string cQuestDefinitionsFileName = "Resources\\QuestDefinitions.xml";

	private const string cChestDefinitionsFileName = "Resources\\EventChests.xml";

	private const string cCampaignDefinitionsFileName = "Resources\\CampaignDefinitions.xml";

	private const string cCreditDefinitionsFileName = "Resources\\CompanyCredits.xml";

	public static RDBDataConnectionMgr Instance;


	private RDBSocket mSocket;

	private RDBSocket.Status mCurrentSocketStatus;

	public bool mCreateRequested;

	public bool mJoinRequested;

	public bool mLaunchRequested;

	public DateTime TimeLastRecv;

	public float cDashboardConnectTimeout = 60f;

	protected DateTime TimeLastConnectProgress;

	protected uint ConnectAutoRetriesUsed;

	public RServiceFrontEnd FrontEndService;

	public RServiceAccount AccountService;

	public RServiceLobby LobbyService;

	public RServiceMatchmaking MatchmakingService;

	public RServiceData DataService;

	public RServiceChat ChatService;

	public RServiceSocial SocialService;

	public RServiceStore StoreService;

	public RServiceContent ContentService;

	public RServiceConfigs ConfigService;

	public RServiceParty PartyService;

	public RServiceQuest QuestService;

	public RServiceOfflineTutorial TutorialService;

	public RServiceLeaderboard LeaderboardService;

	public RServiceGuild GuildService;

	public RServiceAchievement AchievementService;

	public object DiscordService; // [test-harness] Discord not ported

	private System.Threading.Timer mPingTimer;

	private Dictionary<Type, DOnMessageReceived> mMessageCBMap;

	private ReaderWriterLockSlim mMessageCBLock;

	private Dictionary<uint, RDBResponseData> mResponseDataLookup;

	private uint mCallbackInstance;

	public DOnConnectionChanged OnConnectionChanged;

	public DOnVersionMismatch OnVersionMismatch;

	public int mServerConnectPort = 2302;

	public string mServerConnectIP = "10.10.36.39";

	public RDBCBDefinitions ContentDefinitions;

	public RDBCBTemplateList CBTemplateList;

	public RDBCBSceneMappings CBSceneMappings;

	protected List<RDBHero> mHeroes;

	private RGameMgr mMainGameMgr;

	private Thread mMainSocketThread;

	private bool mShutdown;

	private Queue mRecvQueue;

	private bool SuppressDisconnectPopup;

	public RDBDataMap DataMap { get; set; }

	public RDBCardDatabase CardDatabase { get; set; }

	public RDBCBTemplateDefinitions TemplateDefinitions { get; set; }

	public RDBCraftRecipes CraftRecipes { get; set; }

	public RDBQuestDefinitionProtos QuestDefinitionProtos { get; set; }

	public RDBChestDefinitionProtos ChestDefinitionProtos { get; set; }

	public RDBCampaignProtos CampaignProtos { get; set; }

	public RDBBattlegroundBuckets BattlegroundBucketData { get; set; }

	public RDBCredits Credits { get; set; }

	public bool IsInitialized { get; private set; }

	public static RDBDataConnectionMgr GetInstance()
	{
		if (Instance == null)
		{
			Instance = new RDBDataConnectionMgr(); // [test-harness]
			Instance.OneTimeSetup();
		}
		return Instance;
	}

	public void Start()
	{

	}

	public void OnDestroy() // [test-harness] public
	{
		mShutdown = true;
		if (mMainSocketThread != null)
		{
			mMainSocketThread.Join();
		}
		if (SocialService != null)
		{
			SocialService.OnDestroy();
		}
		RDebugLog.Log("DataConnectionMgr shutting down..", 2);
		ShutDown(); // [test-harness]
		Instance = null;
	}

	internal void OneTimeSetup()
	{
		mMessageCBLock = new ReaderWriterLockSlim();
		mMessageCBMap = new Dictionary<Type, DOnMessageReceived>();
		mResponseDataLookup = new Dictionary<uint, RDBResponseData>();
		mRecvQueue = Queue.Synchronized(new Queue());
		if (!LoadDataMap())
		{
			RDebugLog.Error("Hey, we couldn't load the data map file!", 2);
			return;
		}
		mHeroes = DataMap.PlayerCharacters;
		mMainGameMgr = RGameMgr.GetInstance();
		AccountService = new RServiceAccount();
		AccountService.Initialize(this);
		FrontEndService = new RServiceFrontEnd();
		FrontEndService.Initialize(this);
		MatchmakingService = new RServiceMatchmaking();
		MatchmakingService.Initialize(this);
		LobbyService = new RServiceLobby();
		LobbyService.Initialize(this);
		DataService = new RServiceData();
		DataService.Initialize(this);
		ChatService = new RServiceChat();
		ChatService.Initialize(this);
		SocialService = new RServiceSocial();
		SocialService.Initialize(this);
		StoreService = new RServiceStore();
		StoreService.Initialize(this);
		ContentService = new RServiceContent();
		ContentService.Initialize(this);
		ConfigService = new RServiceConfigs();
		ConfigService.Initialize(this);
		PartyService = new RServiceParty();
		PartyService.Initialize(this);
		QuestService = new RServiceQuest();
		QuestService.Initialize(this);
		TutorialService = new RServiceOfflineTutorial();
		TutorialService.Initialize(this);
		LeaderboardService = new RServiceLeaderboard();
		LeaderboardService.Initialize(this);
		GuildService = new RServiceGuild();
		GuildService.Initialize(this);
		AchievementService = new RServiceAchievement();
		AchievementService.Initialize(this);
		ClearAllCallbacks();
		mPingTimer = new System.Threading.Timer(_ => DoPingServer(), null, 3000, 3000); // [test-harness] was InvokeRepeating
	}

	public void DoPingServer()
	{
		if (FrontEndService != null && mSocket != null && mSocket.GetIsReady())
		{
			FrontEndService.ClientPingRequest();
		}
	}

	public void OnPingReceived(DateTime timeSent, TimeSpan roundTripTime)
	{
		if (FrontEndService != null)
		{
			FrontEndService.HandlePingTime(timeSent, roundTripTime);
		}
	}

	[MethodImpl(MethodImplOptions.Synchronized)]
	public void Initialize(string serverIP, int serverPort)
	{
		if (mSocket != null && (mSocket.GetIsConnecting() || mSocket.GetIsReady()))
		{
			RDebugLog.Warning("Tried initializing RDBDataConnectionManager while socket was valid. Skipping..", 2);
			return;
		}
		if (IsInitialized)
		{
			RDebugLog.Warning("Tried initializing RDBDataConnectionManager when it was already initialized. Skipping..", 2);
			return;
		}
		mServerConnectIP = serverIP;
		mServerConnectPort = serverPort;
		if (!mMainGameMgr.GameConfig.RunWithoutServer)
		{
			mSocket = RDBSocket.GetInstance();
			RDBSocket rDBSocket = mSocket;
			rDBSocket.OnPingReceived = (RDBSocket.DOnPingReceived)Delegate.Combine(rDBSocket.OnPingReceived, new RDBSocket.DOnPingReceived(OnPingReceived));
			mCurrentSocketStatus = RDBSocket.Status.None;
			RDebugLog.Log("Socket Initialize sending a TCP Connect request", 2);
			mSocket.Connect(mServerConnectIP, mServerConnectPort);
			TimeLastRecv = DateTime.Now;
			TimeLastConnectProgress = DateTime.Now;
			if (mMainSocketThread == null)
			{
				mShutdown = false;
				mMainSocketThread = new Thread(SocketThreadProc);
				mMainSocketThread.Name = "MainSocketThread";
				mMainSocketThread.Start();
			}
		}
		RDebugLog.Log("Initialized.", 2);
		IsInitialized = true;
	}

	public void Reset()
	{
		RGameMgr instance2 = RGameMgr.GetInstance();
		if (instance2 != null)
		{
			instance2.Reset();
		}
		ResetService(FrontEndService);
		ResetService(AccountService);
		ResetService(LobbyService);
		ResetService(MatchmakingService);
		ResetService(DataService);
		ResetService(ChatService);
		ResetService(SocialService);
		ResetService(StoreService);
		ResetService(ContentService);
		ResetService(ConfigService);
		ResetService(PartyService);
		ResetService(QuestService);
		ResetService(TutorialService);
		ResetService(GuildService);
		ResetService(AchievementService);
	}

	private void ResetService(IRDBService service)
	{
		service?.Reset();
	}

	private bool LoadDataMap()
	{
		string text = TestEnv.ClientFile("Resources\\DataMap.xml");
		try
		{
			DataMap = RDBDataMap.Load(text);
		}
		catch
		{
		}
		if (DataMap == null)
		{
			RDebugLog.Error("ERROR: Unable to load data map file: " + text);
			return false;
		}
		DataMap.InitCardObjects();
		text = TestEnv.ClientFile("Resources\\CardDatabase.xml");
		try
		{
			CardDatabase = RDBCardDatabase.Load(text);
		}
		catch (Exception ex)
		{
			string message = "Excpetion: " + ex.Message + ", stack trace: " + ex.StackTrace;
			RDebugLog.Error(message);
		}
		if (CardDatabase == null)
		{
			RDebugLog.Error("ERROR: Unable to load card database map file: " + text);
			return false;
		}
		foreach (RDBCard card in CardDatabase.Cards)
		{
			if (card.CardPrefab == null)
			{
				RDebugLog.Error($"CardPrefab field cannot be null! ItemGUID: {card.ItemGUID}, CardDisplayName: {card.CardDisplayName}. You won't see any assets show up for this card until this is filled out correctly! ");
			}
			else if (string.Equals(card.CardPrefab, "none", StringComparison.InvariantCultureIgnoreCase))
			{
				if (card.ItemType != CardType.eCardType_Weaver)
				{
					RDebugLog.Warning($"CardPrefab field is set to \"none\"! If this is a weaver, this is okay. Otherwise, you won't see any assets show up for this card until this is filled out correctly! ItemGUID: {card.ItemGUID}, CardDisplayName: {card.CardDisplayName}");
				}
			}
			else
			{
				card.CardIcon = $"Ico_{card.CardPrefab}";
			}
		}
		text = TestEnv.ClientFile("Resources\\CBTemplateDefinitions.xml");
		try
		{
			TemplateDefinitions = RDBCBTemplateDefinitions.Load(text);
		}
		catch (Exception ex2)
		{
			RDebugLog.Error("ERROR:" + ex2);
		}
		if (TemplateDefinitions == null)
		{
			RDebugLog.Error("ERROR: Unable to load Content Block Template Definitions file: " + text);
			return false;
		}
		if (mMainGameMgr == null)
		{
			mMainGameMgr = RGameMgr.GetInstance();
		}
		if (mMainGameMgr.GameConfig.LocalDynamicContent && !LoadLocalDynamicContent())
		{
			return false;
		}
		text = TestEnv.ClientFile("Resources\\CraftRecipes.xml");
		try
		{
			CraftRecipes = RDBCraftRecipes.Load(text);
		}
		catch (Exception ex3)
		{
			RDebugLog.Error("ERROR:" + ex3);
		}
		if (CraftRecipes == null)
		{
			RDebugLog.Error("ERROR: Unable to load Craft Recipes file: " + text);
			return false;
		}
		foreach (RDBCraftRecipe recipe in CraftRecipes.RecipeList)
		{
			RDBCardObject rDBCardObject = DataMap.FindCardObject(recipe.LinkedObjectGUID);
			if (rDBCardObject == null)
			{
				RDebugLog.Warning($"Craft recipe {recipe.GUID} has invalid linked object GUID {recipe.LinkedObjectGUID}");
			}
			else
			{
				rDBCardObject.CraftRecipes.Add(recipe);
			}
		}
		text = TestEnv.ClientFile("Resources\\QuestDefinitions.xml");
		try
		{
			QuestDefinitionProtos = RDBServerQuestDefinitions.Load(text);
		}
		catch (Exception ex4)
		{
			RDebugLog.Error("ERROR:" + ex4);
		}
		if (QuestDefinitionProtos == null)
		{
			RDebugLog.Error("ERROR: Unable to load Quest Definition Protos file: " + text);
			return false;
		}
		text = TestEnv.ClientFile("Resources\\EventChests.xml");
		try
		{
			ChestDefinitionProtos = RDBChestDefinitionProtos.Load(text);
		}
		catch (Exception ex5)
		{
			RDebugLog.Error("ERROR:" + ex5);
		}
		if (ChestDefinitionProtos == null)
		{
			RDebugLog.Error("ERROR: Unable to load Chest Definition Protos file: " + text);
			return false;
		}
		text = TestEnv.ClientFile("Resources\\CompanyCredits.xml");
		try
		{
			if (File.Exists(text)) Credits = RDBCredits.Load(text); // [test-harness] file absent from the uploaded Resources
		}
		catch (Exception ex6)
		{
			RDebugLog.Error("ERROR:" + ex6);
		}
		if (Credits == null)
		{
			RDebugLog.Warning("ERROR: Unable to load Credits: " + text); // [test-harness] CompanyCredits.xml is not in the uploaded Resources; not fatal here
		}
		return true;
	}

	public bool LoadLocalDynamicContent()
	{
		string text = TestEnv.ClientFile("Protodata\\ContentDefinitions.xml");
		try
		{
			ContentDefinitions = RDBCBDefinitions.Load(text);
		}
		catch
		{
		}
		if (ContentDefinitions == null)
		{
			RDebugLog.Error("ERROR: Unable to serialized local content definitions found at: " + text);
			return false;
		}
		foreach (RDBCBContent cBDefinition in ContentDefinitions.CBDefinitions)
		{
			if (!string.IsNullOrEmpty(cBDefinition.TargetAsset))
			{
				cBDefinition.TargetAsset = cBDefinition.TargetAsset.Trim();
			}
		}
		text = TestEnv.ClientFile("Protodata\\CBTemplates.xml");
		try
		{
			CBTemplateList = RDBCBTemplateList.Load(text);
		}
		catch
		{
		}
		if (CBTemplateList == null)
		{
			RDebugLog.Error("ERROR: Unable to serialized local template instances found at: " + text);
			return false;
		}
		text = TestEnv.ClientFile("Protodata\\CBSceneMappings.xml");
		try
		{
			CBSceneMappings = RDBCBSceneMappings.Load(text);
		}
		catch
		{
		}
		if (CBSceneMappings == null)
		{
			RDebugLog.Error("ERROR: Unable to serialized local cb scene mappings found at: " + text);
			return false;
		}
		return true;
	}

	public void DoLocalization()
	{
		DataMap.Localize();
		CardDatabase.Localize();
		if (ChestDefinitionProtos != null)
		{
			ChestDefinitionProtos.Localize();
		}
	}

	public void Reconnect()
	{
		TimeLastRecv = DateTime.Now;
		RDebugLog.Log("Socket Reconnect sending a TCP Connect request", 2);
		mCurrentSocketStatus = RDBSocket.Status.None;
		mSocket.Disconnect();
		mSocket.Connect(mServerConnectIP, mServerConnectPort);
	}

	public void KillSocketThread()
	{
		mShutdown = true;
		if (mMainSocketThread != null)
		{
			mMainSocketThread.Join();
			mMainSocketThread = null;
		}
	}

	public void Disconnect(bool suppressDisconnectMsg = false)
	{
		SuppressDisconnectPopup = suppressDisconnectMsg;
		mCurrentSocketStatus = RDBSocket.Status.None;
		Reset();
		if (mSocket != null)
		{
			mSocket.Disconnect();
		}
	}

	public void ClearAllCallbacks()
	{
		mCallbackInstance++;
		ClearServiceCallbacks(FrontEndService);
		ClearServiceCallbacks(AccountService);
		ClearServiceCallbacks(LobbyService);
		ClearServiceCallbacks(MatchmakingService);
		ClearServiceCallbacks(DataService);
		ClearServiceCallbacks(ChatService);
		ClearServiceCallbacks(SocialService);
		ClearServiceCallbacks(StoreService);
		ClearServiceCallbacks(ContentService);
		ClearServiceCallbacks(ConfigService);
		ClearServiceCallbacks(PartyService);
		ClearServiceCallbacks(QuestService);
		ClearServiceCallbacks(TutorialService);
		ClearServiceCallbacks(AchievementService);
		LeaderboardService.ClearAllCallbacks();
		GuildService.ClearAllCallbacks();
		OnConnectionChanged = null;
		OnVersionMismatch = null;
	}

	private void ClearServiceCallbacks(IRDBService service)
	{
		service?.ClearAllCallbacks();
	}

	public ulong GetMySessionID()
	{
		return mSocket.mSessionID;
	}

	public List<byte> EncryptPassword(string password)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(password);
		byte[] collection = mSocket.EncryptPayload(bytes);
		return new List<byte>(collection);
	}

	public bool RegisterHandler(Type type, DOnMessageReceived cb)
	{
		mMessageCBLock.EnterWriteLock();
		bool result = false;
		if (mMessageCBMap.ContainsKey(type))
		{
			RDebugLog.Error("Duplicate registration for message type: " + type.Name);
		}
		else
		{
			mMessageCBMap.Add(type, cb);
			result = true;
		}
		mMessageCBLock.ExitWriteLock();
		return result;
	}

	private DOnMessageReceived GetMessageCallback(BotNetMessage msg)
	{
		mMessageCBLock.EnterReadLock();
		mMessageCBMap.TryGetValue(msg.GetType(), out var value);
		mMessageCBLock.ExitReadLock();
		return value;
	}

	public void SendPacket(BotNetMessage msg)
	{
		SendPacket(msg, null, null);
	}

	public void SendPacket(BotNetMessage msg, DOnPacketResponse response, object arg)
	{
		if (response != null)
		{
			msg.RequestID = BotNetMessage.GetRandomUInt32();
			RDBResponseData rDBResponseData = new RDBResponseData(msg.RequestID, response, arg);
			rDBResponseData.InstanceID = mCallbackInstance;
			if (mResponseDataLookup.ContainsKey(msg.RequestID))
			{
				RDebugLog.Log($"Duplicated request ID on message: {msg.GetType().Name}", 2);
			}
			else
			{
				RDebugLog.Log($"Register PacketType: [ {msg.GetType().Name} ] RequestID [ {msg.RequestID} ]", 2);
				mResponseDataLookup.Add(rDBResponseData.RequestID, rDBResponseData);
			}
		}
		int logfiltertype = 2;
		if ((object)msg.GetType() == typeof(ClientPingRequest))
		{
			logfiltertype = 4;
		}
		if (!mMainGameMgr.GameConfig.PacketTypesToSkipLogging.Contains(msg.GetType().Name))
		{
			RDebugLog.Log($"RDBConnectionMgr sending packet [{msg.GetType().Name}]", logfiltertype);
		}
		TestHooks.OnPacketSent(msg); // [test-harness]
		mSocket.SendPacket(msg);
	}

	public RDBPlayerAcct GetMyPlayerAcct()
	{
		return AccountService.MyPlayerAccount;
	}

	public RGameMgr GetGameManager()
	{
		return mMainGameMgr;
	}

	public void SetSecurityToken(ulong securityToken)
	{
		mSocket.SetSecurityToken(securityToken);
	}

	public void SocketThreadProc()
	{
		while (!mShutdown)
		{
			TimeSpan timeSpan = DateTime.Now.Subtract(TimeLastRecv);
			if (mSocket.mStatus != RDBSocket.Status.ConnectionPending && timeSpan.Seconds > (int)cDashboardConnectTimeout)
			{
				RDebugLog.Log("Disconnect timeout, last comm " + timeSpan.TotalSeconds, 2);
				mSocket.Disconnect();
			}
			TimeSpan timeSpan2 = DateTime.Now.Subtract(TimeLastConnectProgress);
			if (mCurrentSocketStatus == RDBSocket.Status.ConnectionPending && timeSpan2.Seconds > 5 && 4 > ConnectAutoRetriesUsed)
			{
				ConnectAutoRetriesUsed++;
				RDebugLog.Log("RDBSocket.Status.ConnectionPending... need to use reconnect button or call Reconnect() if there is no button (in Steam after you've linked your account)", 2);
				TimeLastConnectProgress = DateTime.Now;
				Reconnect();
			}
			BotNetMessage packet;
			while (mSocket.RecvPacket(out packet))
			{
				TimeLastRecv = DateTime.Now;
				if ((object)packet.GetType() == typeof(ResponseClientHandshake))
				{
					RDebugLog.Log("Update ResponseClientHandshake", 2);
					ResponseClientHandshake responseClientHandshake = (ResponseClientHandshake)packet;
					RDebugLog.Log($"ResponseClientHandshake: [ {responseClientHandshake.Outcome} ] Reason [ {responseClientHandshake.Reason} ]", 2);
					mRecvQueue.Enqueue(packet);
					mSocket.SetHandshakeComplete();
					ConfigService.RequestServerProtoData();
					TimeLastConnectProgress = DateTime.Now;
				}
				else if ((object)packet.GetType() == typeof(ResponseSecurityHandshake))
				{
					RDebugLog.Log("Update ResponseSecurityHandshake", 2);
					mSocket.RequestClientHandshake();
					TimeLastConnectProgress = DateTime.Now;
					ClientPingRequest packet2 = new ClientPingRequest();
					mSocket.SendPacket(packet2);
				}
				else
				{
					mRecvQueue.Enqueue(packet);
				}
			}
			mSocket.Update();
			Thread.Sleep(1);
		}
	}

	public void Update()
	{
		if (mSocket == null)
		{
			return;
		}
		if (mSocket != null && mCurrentSocketStatus != mSocket.mStatus)
		{
			RDBSocket.Status mStatus = mSocket.mStatus;
			if (mStatus != RDBSocket.Status.ConnectionComplete || (mStatus == RDBSocket.Status.ConnectionComplete && GetIsReadyToSend()))
			{
				if (mStatus == RDBSocket.Status.ConnectionComplete)
				{
					ConnectAutoRetriesUsed = 0u;
				}
				RDebugLog.Log("Connection Status Changed: " + mSocket.mStatus, 2);
				mCurrentSocketStatus = mStatus;
				if (OnConnectionChanged != null)
				{
					if (!SuppressDisconnectPopup)
					{
						OnConnectionChanged(mStatus);
					}
					SuppressDisconnectPopup = false;
				}
			}
		}
		BotNetMessage botNetMessage = null;
		try
		{
			int num = 0;
			bool flag = false;
			while (!flag && mRecvQueue.Count != 0)
			{
				botNetMessage = (BotNetMessage)mRecvQueue.Dequeue();
				if (botNetMessage == null)
				{
					return;
				}
				int logfiltertype = 2;
				if ((object)botNetMessage.GetType() == typeof(PingCharacter) || (object)botNetMessage.GetType() == typeof(ClientPingResponse))
				{
					logfiltertype = 4;
				}
				if ((object)botNetMessage.GetType() == typeof(ResponseClientHandshake))
				{
					RDebugLog.Log("Update ResponseClientHandshake", 2);
					RDebugLog.Log($"Session Token has been received from the server: {mSocket.mSessionID}", 2);
					ResponseClientHandshake responseClientHandshake = (ResponseClientHandshake)botNetMessage;
					if (OnVersionMismatch != null)
					{
						OnVersionMismatch(responseClientHandshake.Outcome, responseClientHandshake.Reason);
					}
				}
				try
				{
					DOnMessageReceived messageCallback = GetMessageCallback(botNetMessage);
					if (messageCallback != null)
					{
						if (!mMainGameMgr.GameConfig.PacketTypesToSkipLogging.Contains(botNetMessage.GetType().Name))
						{
							RDebugLog.Log($"Running registered handler for packet [{botNetMessage.GetType().Name}]", logfiltertype);
						}
						messageCallback(botNetMessage);
					}
					else if ((object)botNetMessage.GetType() != typeof(PingCharacter) && (object)botNetMessage.GetType() != typeof(ClientPingResponse))
					{
						RDebugLog.Warning($"There was no handler registered for packet [{botNetMessage.GetType().Name}]");
					}
					if (botNetMessage.RequestID != 0 && mResponseDataLookup.TryGetValue(botNetMessage.RequestID, out var value) && value.InstanceID == mCallbackInstance)
					{
						mResponseDataLookup.Remove(botNetMessage.RequestID);
						value.Callback(botNetMessage, value.Arg);
					}
				}
				catch (Exception message)
				{
					RDebugLog.Error(message, 2);
				}
				if (++num >= 15)
				{
					flag = true;
				}
			}
		}
		catch (InvalidOperationException message2)
		{
			RDebugLog.Error(message2, 4);
		}
		catch (Exception message3)
		{
			RDebugLog.Error(message3, 2);
		}
		if (MatchmakingService != null)
		{
			MatchmakingService.Update();
		}
		if (SocialService != null)
		{
			SocialService.Update();
		}

	}

	public void ShutDown()
	{
		if (mSocket != null)
		{
			mSocket.Disconnect();
		}
	}

	private void OnApplicationQuit()
	{
	}

	public bool GetIsConnected()
	{
		if (mSocket == null)
		{
			return false;
		}
		return mSocket.GetIsReady();
	}

	public bool GetIsConnecting()
	{
		if (mSocket == null)
		{
			return false;
		}
		return mSocket.GetIsConnecting();
	}

	public bool GetIsReadyToSend()
	{
		if (ConfigService == null)
		{
			return false;
		}
		if (mSocket == null)
		{
			return false;
		}
		if (mSocket.GetIsConnectionReadyForData() && ConfigService.HaveAllConfigsArrived() && mSocket.GetIsReady())
		{
			return true;
		}
		return false;
	}

	public bool GetIsLoggedIn()
	{
		return GetIsConnected() && AccountService.MyPlayerAccount != null && AccountService.MyPlayerAccount.SUID != 0;
	}

	public bool GetConnectionFailed()
	{
		return mSocket.GetFailed();
	}

	public int GetHeroCount()
	{
		return mHeroes.Count;
	}

	public RDBHero GetHero(ulong ID)
	{
		foreach (RDBHero mHero in mHeroes)
		{
			if (mHero.GUID == ID)
			{
				return mHero;
			}
		}
		return null;
	}

	public RDBHero GetHeroByIndex(int index)
	{
		RDBHero result = null;
		try
		{
			result = mHeroes[index];
		}
		catch
		{
		}
		return result;
	}

	public void RequestUserLogin(string userName, string password, string nickname)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(password);
		byte[] collection = mSocket.EncryptPayload(bytes);
		List<byte> password2 = new List<byte>(collection);
		UserLoginRequest userLoginRequest = new UserLoginRequest();
		userLoginRequest.Username = userName;
		userLoginRequest.Password = password2;
		userLoginRequest.Nickname = nickname;
		UserLoginRequest msg = userLoginRequest;
		SendPacket(msg);
	}

	public void RequestSteamLogin(string authToken, ulong steamId)
	{
		SteamLoginRequest steamLoginRequest = new SteamLoginRequest();
		steamLoginRequest.AuthToken = authToken;
		steamLoginRequest.SteamID = steamId;
		SteamLoginRequest msg = steamLoginRequest;
		SendPacket(msg);
	}

	public void RequestValidateAccountForSteam(string username, string password, string authToken, ulong steamId, string nickname)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(password);
		byte[] collection = mSocket.EncryptPayload(bytes);
		List<byte> password2 = new List<byte>(collection);
		RequestValidateAccountForSteam requestValidateAccountForSteam = new RequestValidateAccountForSteam();
		requestValidateAccountForSteam.AuthToken = authToken;
		requestValidateAccountForSteam.SteamID = steamId;
		requestValidateAccountForSteam.Username = username;
		requestValidateAccountForSteam.Password = password2;
		requestValidateAccountForSteam.Nickname = nickname;
		RequestValidateAccountForSteam msg = requestValidateAccountForSteam;
		SendPacket(msg);
	}

	public void SubmitConfirmationCode(string username, string password, string confirmationCode, string nickname)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(password);
		byte[] collection = mSocket.EncryptPayload(bytes);
		List<byte> password2 = new List<byte>(collection);
		RequestSubmitConfirmationCode requestSubmitConfirmationCode = new RequestSubmitConfirmationCode();
		requestSubmitConfirmationCode.ConfirmationCode = confirmationCode;
		requestSubmitConfirmationCode.Username = username;
		requestSubmitConfirmationCode.Password = password2;
		requestSubmitConfirmationCode.Nickname = nickname;
		SendPacket(requestSubmitConfirmationCode);
	}

	public void RequestResendConfirmationCode(string username, string password, string nickname)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(password);
		byte[] collection = mSocket.EncryptPayload(bytes);
		List<byte> password2 = new List<byte>(collection);
		RequestResendConfirmationCode requestResendConfirmationCode = new RequestResendConfirmationCode();
		requestResendConfirmationCode.Username = username;
		requestResendConfirmationCode.Password = password2;
		requestResendConfirmationCode.Nickname = nickname;
		SendPacket(requestResendConfirmationCode);
	}

	internal void SubmitSteamConfirmationCode(string authTicket, string username, string password, ulong steamID, string confirmationCode, string nickname)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(password);
		byte[] collection = mSocket.EncryptPayload(bytes);
		List<byte> password2 = new List<byte>(collection);
		RequestSubmitSteamConfirmationCode requestSubmitSteamConfirmationCode = new RequestSubmitSteamConfirmationCode();
		requestSubmitSteamConfirmationCode.ConfirmationCode = confirmationCode;
		requestSubmitSteamConfirmationCode.AuthToken = authTicket;
		requestSubmitSteamConfirmationCode.Username = username;
		requestSubmitSteamConfirmationCode.Password = password2;
		requestSubmitSteamConfirmationCode.SteamID = steamID;
		requestSubmitSteamConfirmationCode.Nickname = nickname;
		SendPacket(requestSubmitSteamConfirmationCode);
	}

	public void RequestResendSteamConfirmationCode(string authToken, ulong steamID)
	{
		RequestResendSteamConfirmationCode requestResendSteamConfirmationCode = new RequestResendSteamConfirmationCode();
		requestResendSteamConfirmationCode.AuthToken = authToken;
		requestResendSteamConfirmationCode.SteamID = steamID;
		SendPacket(requestResendSteamConfirmationCode);
	}

	public void RequestUserRegistration(string emailAddress, string username, string password, string locale, bool newsletter, string steamAuthToken, ulong steamID, string referralCode)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(password);
		byte[] collection = mSocket.EncryptPayload(bytes);
		List<byte> password2 = new List<byte>(collection);
		UserRegisterRequest userRegisterRequest = new UserRegisterRequest();
		userRegisterRequest.EmailAddress = emailAddress;
		userRegisterRequest.Username = username;
		userRegisterRequest.Password = password2;
		userRegisterRequest.Locale = locale;
		userRegisterRequest.IsNewsletterSubscriber = newsletter;
		userRegisterRequest.AuthToken = steamAuthToken;
		userRegisterRequest.SteamID = steamID;
		userRegisterRequest.ReferralCode = referralCode;
		SendPacket(userRegisterRequest);
	}

	public void RequestTencentLogin(ulong partnerAccountID, string tclsSessionKey, string gameSignature)
	{
	}

	[Obsolete]
	private static string GetMD5HashString(string unhashed)
	{
		byte[] bytes = Encoding.ASCII.GetBytes(unhashed);
		MD5 mD = MD5.Create();
		byte[] array = mD.ComputeHash(bytes);
		StringBuilder stringBuilder = new StringBuilder();
		for (int i = 0; i < array.Length; i++)
		{
			stringBuilder.Append(array[i].ToString("x2"));
		}
		return stringBuilder.ToString();
	}
}
