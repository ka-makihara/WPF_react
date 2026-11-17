using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using WpfApp1_cmd.ViewModel;
using WpfLcuCtrlLib;

namespace WpfApp1_cmd.Models
{
    public class CheckableItem : ViewModelBase
    {
        private string? _name;
        public string? Name
        {
            get => _name;
            set => _name = value;
        }
        private MachineType? _itemType;
        public MachineType? ItemType { get => _itemType; set => _itemType = value; }

        public ReactivePropertySlim<bool?> IsSelected { get; set; } = new ReactivePropertySlim<bool?>(true);
        public ReactivePropertySlim<bool?> IsExpanded { get; set; } = new ReactivePropertySlim<bool?>(false);

		private string? _toolTipText;
		public string? ToolTipText
		{
			get => _toolTipText;
			set => SetProperty(ref _toolTipText, value);
		}

		private string? _iconToolTipText = "";
		public string? IconToolTipText
		{
			get => _iconToolTipText;
			set => SetProperty(ref _iconToolTipText, value);
		}

		private ErrorCode _errCode = ErrorCode.OK;
		public ErrorCode ErrCode
		{
			get => _errCode;
			set
			{
				SetProperty(ref _errCode, value);
				if( _errCode != ErrorCode.OK)
				{
					IsSelected.Value = false;
				}
			}
		}
		public ItemStatus Status { get; set; } = ItemStatus.OK;

		// ツリーのアイテムにアイコンを表示するかどうか
		public bool IsIconVisible => Status != ItemStatus.OK;

		// アイコンの種類を返す
		public string IconKind
		{
			get
			{
				return Status switch
				{
					ItemStatus.NG => "NetworkOffOutline",
					ItemStatus.UNKNOWN => "MapMarkerQuestionOutline",
					ItemStatus.NOT_SUPPORTED => "AlertOutline",
					_ => "InformationOutline"
				};
			}
		}

		public BitmapImage ImagePath { get; set; }

		public CheckableItem()
        {
			ToolTipText = "No information.";
		}

		public string GetViewName()
		{
			string viewName = "";

			if (this is LcuInfo lcuInfo)
			{
				viewName = $"LcuView_{Name}";
			}
			else if (this is MachineInfo machineInfo)
			{
				string lcuName = machineInfo.Parent.Name;
				viewName = $"MachineView_{lcuName}_{Name}";
			}
			else if (this is ModuleInfo moduleInfo)
			{
				string machineName = moduleInfo.Parent.Name;
				viewName = $"ModuleView_{machineName}_{Name}";
			}
			return viewName;
		}
	}

    public class LcuInfo : CheckableItem
    {
        //LcuInfo の Name は ライン名
        // LCUの名前は、LcuCtrl.Name で取得する
        //    LcuCtrl.Name は  LCUのPC名(==IPAddress)であり、アクセスに使用

		private string? _ftpUser;
        public string? FtpUser { get => _ftpUser; set => _ftpUser = value; }

        private string? _ftpPassword;
        public string? FtpPassword { get => _ftpPassword; set => _ftpPassword = value; }

		private ReactiveCollection<MachineInfo> _machines = [];
        public ReactiveCollection<MachineInfo> Children
        {
            get => _machines;
            set => _machines = value;
        }
        private void AddMachine(MachineInfo machine)
        {
            machine.Parent = this;
        }

		/// <summary>
		/// 子の選択状態を更新(全て選択/全て選択解除, viewModelで使用)
		/// </summary>
		/// <param name="value"></param>
		public void UpdateChildren(bool? value)
		{
			foreach( var machine in Children)
			{
				machine.IsSelected.Value = value;
			}
		}

		public void UpdateSelf(bool? value)
		{
			if( IsSelected.Value == value)
			{
				return;
			}
			IsSelected.Value = Utility.CheckState(Children);
		}

		public void Update(bool? value)
		{
			//親がいないので何もしない
		}

		public LcuInfo(
			string name,
			int id = 0,
			WpfLcuCtrlLib.IFileTransferClient? fileTransferClient = null,
			WpfLcuCtrlLib.ILcuWebApiClient? webApiClient = null,
			Action<string>? log = null)
        {
			IsSelected.Value = true;
			LcuId = id;
			_lcuCtrl = new(name, id, fileTransferClient, webApiClient, log);

			_machines.ObserveAddChanged().Subscribe(x => AddMachine(x));
			//IsSelected.Subscribe(x => Update(x));
        }

        public string Version { get; set; } = "V1.00";
        private LcuCtrl _lcuCtrl;
        public LcuCtrl LcuCtrl { get => _lcuCtrl; set => _lcuCtrl = value; }
        public LineInfo LineInfo { get; set; }
        public long DiskSpace { get; set; }
        public bool IsUpdateOk { get; set; } = true;
		public int LcuId { get; set; }
	}

    public class MachineInfo : CheckableItem
    {
		private Machine? _machine;
        public Machine? Machine { get => _machine; set => _machine = value; }

        public LcuInfo? Parent { get; set; }

        private ReactiveCollection<BaseInfo> _bases = [];
        public ReactiveCollection<BaseInfo> Bases
        {
            get => _bases;
            set => _bases = value;
        }
        private ReactiveCollection<ModuleInfo> _modules = [];
        public ReactiveCollection<ModuleInfo> Children
        {
            get => _modules;
            set => _modules = value;
        }

        public string ModelName { get => Machine.ModelName; }
        public string MachineType { get => Machine.MachineType; }

        private void AddBase(BaseInfo baseInfo)
        {
            baseInfo.Parent = this;
        }
        private void AddModule(ModuleInfo module)
        {
            module.Parent = this;
        }

		public void UpdateSelf(bool? value)
		{
			/*
			if( Config.Options.ContainsMachineType(MachineType) == false )
			{
				IsSelected.Value = false;
				return; // 親のMachineTypeが対象外機種の場合は、Machineの選択状態を無効化
			}
			*/
			IsSelected.Value = Utility.CheckState(Children);
		}

		/// <summary>
		/// 子の選択状態を更新(全て選択/全て選択解除, viewModelで使用)
		/// </summary>
		/// <param name="value"></param>
		public void UpdateChildren(bool? value)
		{
			foreach (var module in Children)
			{
				module.IsSelected.Value = value;
			}
		}

		public void Update(bool? value)
		{
			Parent?.UpdateSelf(value);
		}

        public MachineInfo()
        {
            _bases.ObserveAddChanged().Subscribe(x => AddBase(x));
            _modules.ObserveAddChanged().Subscribe(x => AddModule(x));
            IsSelected.Subscribe(x => Update(x));
        }
    }

    public class BaseInfo : CheckableItem
    {
        private Base? _base;
        public Base? Base { get => _base; set => _base = value; }

        private int _baseId;
        public int BaseId { get => _baseId; set => _baseId = value; }

        private int _baseType;
        public int BaseType { get => _baseType; set => _baseType = value; }

        private string? _ipAddress;
        public string? IPAddress { get => _ipAddress; set => _ipAddress = value; }

        private int _position;
        public int Position { get => _position; set => _position = value; }

        private string? _conveyor;
        public string? Conveyor { get => _conveyor; set => _conveyor = value; }

        public MachineInfo? Parent { get; set; }

        private ReactiveCollection<ModuleInfo> _modules = [];
        public ReactiveCollection<ModuleInfo> Children
        {
            get => _modules;
            set => _modules = value;
        }
        private void AddModule(ModuleInfo module)
        {
            module.Parent = Parent;
            //Debug.WriteLine($"AddModule: {module.Name}");
        }
        public BaseInfo()
        {
            Children.ObserveAddChanged().Subscribe(x => AddModule(x));
        }
    }

    public class ModuleInfo : CheckableItem
    {
		private Module? _module;
        public Module? Module { get => _module; set => _module = value; }

        public MachineInfo? Parent { get; set; }

        // Treeで表示するためには Children が必要(表示させないためにプロパティを UnitVersions としている)
        private ReactiveCollection<UnitVersion> _unitVersions = [];
        public ReactiveCollection<UnitVersion> UnitVersions
        {
            get => _unitVersions;
            set
            {
                _unitVersions = value;
                SetProperty(ref _unitVersions, value);
            }
        }

        public int ID { get => Module.ModuleId; }
        public int Pos { get => Module.LogicalPos; }
        public string IPAddress { get; set; } = ""; // 本来Moduleにはない情報だが、アクセスの利便性のために追加
        public IniFileParser? UpdateInfo { get; set; } = null;
		public IniFileParser? MachineUpdateInfo { get; set; }
		public string[] UpdateStrings;
		public string[]? MachineUpdateStrings { get; set; }
		public UnitInfoLoadStatus UpdateInfoLoaded { get; set; } = UnitInfoLoadStatus.NotLoaded;

		public void ReplaceUnitVersions(IReadOnlyList<UnitVersion> versions)
		{
			ArgumentNullException.ThrowIfNull(versions);
			var selections = UnitVersions.ToLookup(unit => unit.Name, unit => unit.IsSelected.Value);
			foreach (UnitVersion unit in versions)
			{
				if (!unit.IsUpdatable)
				{
					unit.IsSelected.Value = false;
				}
				else if (selections.Contains(unit.Name))
				{
					unit.IsSelected.Value = selections[unit.Name].First();
				}
			}

			UnitVersions.Clear();
			foreach (UnitVersion unit in versions)
			{
				UnitVersions.Add(unit);
			}
			UpdateSelf(null);
		}

		public void SetUpdateInfo(string path)
		{
			if (System.IO.File.Exists(path) == false)
			{
				Debug.WriteLine($"UpdateInfo file not found: {path}");
				return;
			}
			UpdateInfo = new IniFileParser(path);

			//UpdateCommon.inf　を読み込んでおく
			UpdateStrings = System.IO.File.ReadAllLines(path, Encoding.GetEncoding(Define.TXT_ENCODING));	
		}

        private void AddUnitVersion(UnitVersion unitVersion)
        {
            unitVersion.Parent = this;
            Debug.WriteLine($"AddUnitVersion: {unitVersion.Name}");
        }

		public void UpdateSelf(bool? value)
		{
			/*
			if( Parent != null && Config.Options.ContainsMachineType(Parent.MachineType) == false)
			{
				// 親のMachineTypeが対象外機種の場合は、Moduleの選択状態を無効化
				IsSelected.Value = false;
				return;
			}
			*/
			IsSelected.Value = Utility.CheckSelectableUnitSelectionState(UnitVersions);
/*
			if (value == true)
			{
				//全ての子が選択されている==true, 一つでも選択されていない==null
				IsSelected.Value = (trueCount == UnitVersions.Count) ? true : null ;
			}
			else
			{
				//子が一つでも選択されている==null, 全て選択されていない==false
				IsSelected.Value = (trueCount == 0 && nullCount == 0) ? false : null ;
			}
*/
		}

		/// <summary>
		/// 子の選択状態を更新(全て選択/全て選択解除, viewModelで使用)
		/// </summary>
		/// <param name="value"></param>
		public void UpdateChildren(bool? value)
		{
			foreach (var unit in UnitVersions)
			{
				unit.IsSelected.Value = value;
			}
		}

		public void Update(bool? value)
		{
			Parent?.UpdateSelf(value);
		}

		public ModuleInfo()
        {
            UnitVersions.ObserveAddChanged().Subscribe(x => AddUnitVersion(x));
            IsSelected.Subscribe(x => Update(x));
        }

		public MachineInfo? GetMachineInfo()
		{
			return Parent;
		}
    }
}
