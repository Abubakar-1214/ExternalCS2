using System;
using System.Numerics;

namespace CS2GameHelper.Core
{
    public class CompositeAimProvider : IAimCorrectionProvider, IDisposable
    {
        private readonly StatisticalAimProvider _stat;
        private readonly NeuralAimProvider _neural;

        public CompositeAimProvider()
        {
            _stat = new StatisticalAimProvider();
            _neural = new NeuralAimProvider();
        }

        public Vector2 GetCorrection(in AimContext ctx)
        {
            // Boost-схема: нейросеть учит только остаток после статистической
            // поправки, поэтому сумматор не удваивает одну и ту же поправку.
            var stat = _stat.GetCorrection(in ctx);
            var neuralBoost = _neural.GetCorrection(in ctx);
            var result = stat + neuralBoost;
            return float.IsFinite(result.X) && float.IsFinite(result.Y) ? result : Vector2.Zero;
        }

        public void AddObservation(in AimContext ctx, float residualX, float residualY)
        {
            _stat.AddObservation(in ctx, residualX, residualY);
            var statPrediction = _stat.GetCorrection(in ctx);
            _neural.AddObservation(in ctx, residualX - statPrediction.X, residualY - statPrediction.Y);
        }

        public void ConfirmHit()
        {
            _stat.ConfirmHit();
            _neural.ConfirmHit();
        }

        public void Save()
        {
            _stat.Save();
            _neural.Save();
        }

        public void Dispose()
        {
            (_stat as IDisposable)?.Dispose();
            _neural.Dispose();
        }
    }
}