using UnityEngine;
using System.Collections.Generic;
using System.Linq;

[System.Serializable]
public class GridPosition
{
    public float x, y, z;
    public Vector3 ToVector3() => new Vector3(x, y, z);
}

[System.Serializable]
public class TaskConfig
{
    public string configName;
    public List<GridPosition> rewardPositions; //V: always traversed forward (A -> last); backward trials were removed
}

[System.Serializable]
public class PackageData
{
    public List<TaskConfig> tasks;
    public int trialsPerTask; //V: total trials per task, played half in one part and half in a later part
    public float gridStepSize;
}

//V: one block = one task played for half of its trials within one part
//V: firstTrial is 0-based like the logged trial column: 0 = trials 1-2, 2 = trials 3-4
[System.Serializable]
public class PlayedBlock
{
    public string configName;
    public int part;
    public int firstTrial;
}

[System.Serializable]
public class PlayedHistory
{
    public List<PlayedBlock> played = new List<PlayedBlock>();
}

[DefaultExecutionOrder(-10)] //V: ensures the Awake() in this script runs before any other Awake()

//V: online 2x2 split: every task is played in 2 different parts, trials 1-2 in one part and trials 3-4 in a later one.
//V: Each block is drawn at random from what's allowed at that moment (see NextBlock). The played list lives in memory
//V: (survives scene changes) and is mirrored to browser storage (PlayerPrefs -> IndexedDB on WebGL), keyed by
//V: participant, so a page reload carries on where it left off.
public class TaskPackageManager : MonoBehaviour
{
    public static TaskPackageManager Instance { get; private set; } //V: { get; private set; } ensures anyone can read BUT only code in taskPackagemanager class can write
    public PackageData Data { get; private set; }
    public int CurrentPart { get; private set; }

    public int TrialsPerBlock => Data.trialsPerTask / 2;
    public int BlocksPerPart => Data.tasks.Count * 2 / 3; //V: each task is played in 2 of the 3 parts (9 tasks -> 6 blocks per part)

    private PlayedHistory _history = new PlayedHistory();
    private string _historyKey = null; //V: PlayerPrefs key the history is saved under; null until the participant is known
    private const string _keyPrefix = "ABCD_2x2_"; //V: different from the 4x1 version's key so an old save in the same browser can't interfere

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(gameObject); return; }
        Instance = this;
        DontDestroyOnLoad(gameObject);

        if (Display.displays.Length > 1) //V: activate second display
        {
            Display.displays[1].Activate(3840, 2160, 120);
            Application.targetFrameRate = 120;
        }

        LoadTasks();
    }

    void LoadTasks()
    {
        string resourcePath = "Tasks/fMRI_tasks_new";
        TextAsset taskFile = Resources.Load<TextAsset>(resourcePath);

        if (taskFile == null)
        {
            Debug.LogError($"[PackageManager] Could not load: Resources/{resourcePath}");
            return;
        }

        Data = JsonUtility.FromJson<PackageData>(taskFile.text);
        Debug.Log($"[PackageManager] Loaded {Data.tasks.Count} tasks, {BlocksPerPart} blocks per part, {TrialsPerBlock} trials per block");
    }

    //V: called by rewardManager when a Part scene loads; also (re)loads the saved history once the participant is known
    public void BeginPart(int part)
    {
        CurrentPart = part;
        DataLogger.Instance?.SetPart(part);
        LoadHistoryForParticipant();
        Debug.Log($"[PackageManager] Part {part}, {_history.played.Count(p => p.part == part)}/{BlocksPerPart} blocks already played");
    }

    //V: the key uses the full info string from Pavlovia (participant|study|session) so a re-run of the same
    //V: participant ID in a new session starts fresh, while a reload within the same session resumes
    void LoadHistoryForParticipant()
    {
#if UNITY_EDITOR
        return; //V: in-memory only in the Editor, otherwise TEST_PARTICIPANT would run out of tasks after one play-through
#else
        string info = DataLogger.Instance != null ? DataLogger.Instance.ParticipantInfo : null;
        if (string.IsNullOrEmpty(info))
        {
            Debug.LogWarning("[PackageManager] Participant info not received yet - played blocks kept in memory only for now");
            return;
        }

        string key = _keyPrefix + info;
        if (key == _historyKey) return; //V: already loaded for this participant

        //V: merge what's saved with anything played before the participant info arrived, then save the union
        PlayedHistory saved = ReadHistory(key);
        foreach (PlayedBlock p in _history.played)
            if (!saved.played.Any(s => s.configName == p.configName && s.firstTrial == p.firstTrial)) saved.played.Add(p);

        _history = saved;
        _historyKey = key;
        SaveHistory();
#endif
    }

    static PlayedHistory ReadHistory(string key)
    {
        string json = PlayerPrefs.GetString(key, "");
        if (string.IsNullOrEmpty(json)) return new PlayedHistory();
        return JsonUtility.FromJson<PlayedHistory>(json) ?? new PlayedHistory();
    }

    void SaveHistory()
    {
        if (_historyKey == null) return;
        PlayerPrefs.SetString(_historyKey, JsonUtility.ToJson(_history));
        PlayerPrefs.Save(); //V: on WebGL this flushes to IndexedDB straight away
    }

    //V: randomly picks the next block for the current part; null if the part is done
    public PlayedBlock NextBlock()
    {
        if (!HasMoreTasks()) return null;

        List<PlayedBlock> played = _history.played;
        List<string> playedHere = played.Where(p => p.part == CurrentPart).Select(p => p.configName).ToList();
        List<string> available = Data.tasks.Select(t => t.configName).Where(n => !playedHere.Contains(n)).ToList(); //V: a task at most once per part

        List<string> notStarted = available.Where(n => !played.Any(p => p.configName == n)).ToList();         //V: trials 1-2 still to play
        List<string> waiting = available.Where(n => played.Count(p => p.configName == n) == 1).ToList();        //V: trials 1-2 played in an earlier part, 3-4 still to play

        //V: no task can start in Part 3 (its trials 3-4 would have nowhere to go), so every task must start by the end of Part 2.
        //V: starting a new task with probability (tasks not started / slots left) guarantees that, while keeping their
        //V: position within the part random (in Part 1 nothing is waiting, so every pick starts a new task)
        int slotsLeft = BlocksPerPart - playedHere.Count;
        bool startNew = CurrentPart < 3 && notStarted.Count > 0 &&
                        (waiting.Count == 0 || Random.Range(0, slotsLeft) < notStarted.Count);

        List<string> pool = startNew ? notStarted : waiting;
        if (pool.Count == 0)
        {
            Debug.LogError($"[PackageManager] No block can be played in Part {CurrentPart} - check the task JSON (task count must be a multiple of 3)");
            return null;
        }

        PlayedBlock block = new PlayedBlock
        {
            configName = pool[Random.Range(0, pool.Count)],
            part = CurrentPart,
            firstTrial = startNew ? 0 : TrialsPerBlock
        };
        Debug.Log($"[PackageManager] Part {CurrentPart}: picked {block.configName}, trials {block.firstTrial + 1}-{block.firstTrial + TrialsPerBlock}");
        return block;
    }

    //V: called when all trials of a block are done; saved straight away
    public void MarkBlockDone(PlayedBlock block)
    {
        _history.played.Add(block);
        SaveHistory();
    }

    public bool HasMoreTasks() => _history.played.Count(p => p.part == CurrentPart) < BlocksPerPart;

    //V: 1-based number of the block currently being played in this part (for the Pavlovia progress display)
    public int CurrentTaskNumber() => _history.played.Count(p => p.part == CurrentPart) + 1;

    public List<TaskConfig> GetAllTasks() => Data.tasks.ToList();
}
