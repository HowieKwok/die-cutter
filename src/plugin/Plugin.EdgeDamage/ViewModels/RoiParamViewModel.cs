using Plugin.EdgeDamage.Models;
using System;

namespace Plugin.EdgeDamage.ViewModels
{
    public sealed class RoiParamViewModel : BindableBase
    {
        private readonly Action edited;

        public RoiParamViewModel(EdgeDamageRoi model, Action onEdited = null)
        {
            Model = model;
            edited = onEdited;
        }

        public EdgeDamageRoi Model { get; }
        public bool Enabled { get => Model.Enabled; set { Model.Enabled = value; OnPropertyChanged(); edited?.Invoke(); } }
        public int Index { get => Model.Index; set { Model.Index = value; OnPropertyChanged(); } }
        public string Name { get => Model.Name; set { Model.Name = value; OnPropertyChanged(); } }
        public double CenterRow { get => Model.CenterRow; set { Model.CenterRow = value; OnPropertyChanged(); edited?.Invoke(); } }
        public double CenterCol { get => Model.CenterCol; set { Model.CenterCol = value; OnPropertyChanged(); edited?.Invoke(); } }
        public double AngleDeg { get => Model.AngleDeg; set { Model.AngleDeg = value; OnPropertyChanged(); edited?.Invoke(); } }
        public double Length1 { get => Model.Length1; set { Model.Length1 = value; OnPropertyChanged(); edited?.Invoke(); } }
        public double Length2 { get => Model.Length2; set { Model.Length2 = value; OnPropertyChanged(); edited?.Invoke(); } }
    }
}
