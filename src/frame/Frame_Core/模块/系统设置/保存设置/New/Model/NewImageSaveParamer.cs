using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FrameCommunity.DataOperation;

namespace Frame_Core
{
    public class NewImageSaveParamer : FrameCommunity.DataOperation.JsonSerializationOperation
    {
        /// <summary>
        /// 工艺（所属相机）
        /// </summary>
        private List<ImageSaveParamConfig> _ImageSaveConfigItems = new List<ImageSaveParamConfig>();
        public List<ImageSaveParamConfig> ImageSaveConfigItems
        {
            get => _ImageSaveConfigItems;
            set { _ImageSaveConfigItems = value; }
        }

        /// <summary>大图/EA 渲染图已从「渲染图」行拆成独立参数行；旧配置迁移一次后置 true。</summary>
        public bool ScreenshotSplitMigrated { get; set; }

        /// <summary>
        /// 五金旧配置里大图/EA 渲染图共用 ScreenshotSaveParamer，升级后改读 BigScreenshot/EAScreenshot 行（默认不保存）。
        /// 迁移让这两行继承原「渲染图」行，避免升级后静默停存；只跑一次。
        /// </summary>
        public void MigrateScreenshotSplit()
        {
            if (ScreenshotSplitMigrated) return;
            if (ImageSaveConfigItems != null)
            {
                foreach (ImageSaveParamConfig config in ImageSaveConfigItems)
                {
                    if (config == null || config.ScreenshotSaveParamer == null) continue;
                    Screenshot_SaveParamer source = config.ScreenshotSaveParamer;
                    config.BigScreenshotSaveParamer = new BigScreenshot_SaveParamer
                    {
                        ImageFormat = source.ImageFormat,
                        SaveMode = source.SaveMode,
                        IsHighDefinitionCapture = source.IsHighDefinitionCapture
                    };
                    config.EAScreenshotSaveParamer = new Screenshot_SaveParamer
                    {
                        ImageFormat = source.ImageFormat,
                        SaveMode = source.SaveMode,
                        IsHighDefinitionCapture = source.IsHighDefinitionCapture
                    };
                }
            }
            ScreenshotSplitMigrated = true;
            Save();
        }

        /// <summary>
        /// 读取此参数会执行
        /// </summary>
        public override void Init(int length)
        {
            if (ImageSaveConfigItems == null) ImageSaveConfigItems = new List<ImageSaveParamConfig>();
            while (ImageSaveConfigItems.Count < length)
            {
                ImageSaveConfigItems.Add(new ImageSaveParamConfig());
            }       
        }
    }
}
